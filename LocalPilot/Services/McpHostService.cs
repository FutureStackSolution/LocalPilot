using LocalPilot.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPilot.Services
{
    public sealed class McpServerConfig
    {
        [JsonProperty("command")]
        public string Command { get; set; }

        [JsonProperty("args")]
        public List<string> Args { get; set; } = new List<string>();

        [JsonProperty("env")]
        public Dictionary<string, string> Env { get; set; } = new Dictionary<string, string>();

        [JsonProperty("disabled")]
        public bool Disabled { get; set; }
    }

    internal sealed class McpConfigFile
    {
        [JsonProperty("mcpServers")]
        public Dictionary<string, McpServerConfig> McpServers { get; set; } = new Dictionary<string, McpServerConfig>();
    }

    /// <summary>
    /// Standard MCP (Model Context Protocol) stdio JSON-RPC 2.0 host.
    /// Lazily launches configured servers from .localpilot/mcp.json or %AppData%\LocalPilot\mcp.json
    /// and exposes their tools as IAgentTool adapters in ToolRegistry.
    /// </summary>
    public sealed class McpHostService : IDisposable
    {
        public static McpHostService Instance { get; } = new McpHostService();

        private readonly SemaphoreSlim _initLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, McpServerConnection> _servers
            = new ConcurrentDictionary<string, McpServerConnection>(StringComparer.OrdinalIgnoreCase);

        private string _lastWorkspaceRoot;
        private DateTime _lastConfigStampUtc;
        private bool _initialized;

        private McpHostService() { }

        public bool HasAnyServers => !_servers.IsEmpty;

        public static bool HasConfiguredMcp(string workspaceRoot)
        {
            foreach (var path in GetConfigPaths(workspaceRoot))
            {
                if (File.Exists(path)) return true;
            }
            return false;
        }

        private static IEnumerable<string> GetConfigPaths(string workspaceRoot)
        {
            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LocalPilot", "mcp.json");
            yield return appData;
            if (!string.IsNullOrEmpty(workspaceRoot))
            {
                yield return Path.Combine(workspaceRoot, ".localpilot", "mcp.json");
            }
        }

        public async Task EnsureInitializedAsync(string workspaceRoot, ToolRegistry registry, CancellationToken ct)
        {
            if (registry == null || !HasConfiguredMcp(workspaceRoot)) return;

            var configs = LoadMergedConfigs(workspaceRoot, out DateTime latestWriteUtc);
            if (configs.Count == 0) return;

            await _initLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_initialized &&
                    string.Equals(_lastWorkspaceRoot, workspaceRoot, StringComparison.OrdinalIgnoreCase) &&
                    latestWriteUtc == _lastConfigStampUtc)
                {
                    return;
                }

                ShutdownServers();
                var discoveredTools = new List<IAgentTool>();

                foreach (var kvp in configs)
                {
                    if (ct.IsCancellationRequested) break;
                    if (kvp.Value == null || kvp.Value.Disabled || string.IsNullOrWhiteSpace(kvp.Value.Command)) continue;

                    var conn = new McpServerConnection(kvp.Key, kvp.Value, workspaceRoot);
                    if (await conn.StartAndInitializeAsync(ct).ConfigureAwait(false))
                    {
                        _servers[kvp.Key] = conn;
                        var tools = await conn.ListToolsAsync(ct).ConfigureAwait(false);
                        discoveredTools.AddRange(tools);
                    }
                    else
                    {
                        conn.Dispose();
                    }
                }

                registry.RegisterMcpTools(discoveredTools);
                _lastWorkspaceRoot = workspaceRoot;
                _lastConfigStampUtc = latestWriteUtc;
                _initialized = true;
                LocalPilotLogger.Log($"[MCP] Initialized {_servers.Count} server(s), registered {discoveredTools.Count} MCP tool(s).", LogCategory.Agent);
            }
            finally
            {
                _initLock.Release();
            }
        }

        private static Dictionary<string, McpServerConfig> LoadMergedConfigs(string workspaceRoot, out DateTime latestWriteUtc)
        {
            var merged = new Dictionary<string, McpServerConfig>(StringComparer.OrdinalIgnoreCase);
            latestWriteUtc = DateTime.MinValue;

            foreach (var path in GetConfigPaths(workspaceRoot))
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var writeUtc = File.GetLastWriteTimeUtc(path);
                    if (writeUtc > latestWriteUtc) latestWriteUtc = writeUtc;

                    var parsed = JsonConvert.DeserializeObject<McpConfigFile>(File.ReadAllText(path));
                    if (parsed?.McpServers != null)
                    {
                        foreach (var kvp in parsed.McpServers)
                        {
                            merged[kvp.Key] = kvp.Value;
                        }
                    }
                }
                catch (Exception ex)
                {
                    LocalPilotLogger.LogError($"[MCP] Failed reading config {path}", ex, LogCategory.Agent);
                }
            }
            return merged;
        }

        public void ShutdownServers()
        {
            foreach (var kvp in _servers)
            {
                try { kvp.Value.Dispose(); } catch { }
            }
            _servers.Clear();
            _initialized = false;
        }

        public void Dispose()
        {
            ShutdownServers();
            _initLock.Dispose();
        }
    }

    internal sealed class McpServerConnection : IDisposable
    {
        private readonly string _serverName;
        private readonly McpServerConfig _config;
        private readonly string _workspaceRoot;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JObject>> _pending
            = new ConcurrentDictionary<int, TaskCompletionSource<JObject>>();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private Process _process;
        private StreamWriter _stdin;
        private int _nextId = 0;
        private bool _disposed;

        public string ServerName => _serverName;

        public McpServerConnection(string serverName, McpServerConfig config, string workspaceRoot)
        {
            _serverName = serverName;
            _config = config;
            _workspaceRoot = workspaceRoot;
        }

        public async Task<bool> StartAndInitializeAsync(CancellationToken ct)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = _config.Command,
                    Arguments = _config.Args != null ? string.Join(" ", _config.Args.Select(QuoteArg)) : "",
                    WorkingDirectory = !string.IsNullOrEmpty(_workspaceRoot) && Directory.Exists(_workspaceRoot) ? _workspaceRoot : Environment.CurrentDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                if (_config.Env != null)
                {
                    foreach (var kvp in _config.Env)
                    {
                        startInfo.EnvironmentVariables[kvp.Key] = kvp.Value ?? "";
                    }
                }

                _process = Process.Start(startInfo);
                if (_process == null) return false;

                _stdin = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                _ = Task.Run(ReadLoopAsync);
                _ = Task.Run(DrainStderrAsync);

                var initParams = new JObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JObject(),
                    ["clientInfo"] = new JObject { ["name"] = "LocalPilot", ["version"] = "2.0.0" }
                };

                var resp = await SendRequestAsync("initialize", initParams, ct).ConfigureAwait(false);
                if (resp == null || resp["error"] != null) return false;

                await SendNotificationAsync("notifications/initialized", new JObject(), ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError($"[MCP:{_serverName}] Startup failed", ex, LogCategory.Agent);
                return false;
            }
        }

        public async Task<List<IAgentTool>> ListToolsAsync(CancellationToken ct)
        {
            var result = new List<IAgentTool>();
            try
            {
                var resp = await SendRequestAsync("tools/list", new JObject(), ct).ConfigureAwait(false);
                var tools = resp?["result"]?["tools"] as JArray;
                if (tools == null) return result;

                foreach (var t in tools.OfType<JObject>())
                {
                    string rawName = t["name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(rawName)) continue;
                    string desc = t["description"]?.ToString() ?? $"MCP tool {rawName} from {_serverName}";
                    string schemaJson = t["inputSchema"]?.ToString(Formatting.None) ?? "{}";
                    result.Add(new McpToolAdapter(this, _serverName, rawName, desc, schemaJson));
                }
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError($"[MCP:{_serverName}] tools/list failed", ex, LogCategory.Agent);
            }
            return result;
        }

        public async Task<ToolResponse> CallToolAsync(string toolName, Dictionary<string, object> args, CancellationToken ct)
        {
            try
            {
                var callParams = new JObject
                {
                    ["name"] = toolName,
                    ["arguments"] = args != null ? JObject.FromObject(args) : new JObject()
                };

                var resp = await SendRequestAsync("tools/call", callParams, ct).ConfigureAwait(false);
                if (resp == null)
                    return new ToolResponse { IsError = true, Output = $"MCP server '{_serverName}' did not respond." };

                if (resp["error"] != null)
                    return new ToolResponse { IsError = true, Output = resp["error"]?["message"]?.ToString() ?? resp["error"].ToString() };

                var resObj = resp["result"] as JObject;
                bool isError = resObj?["isError"]?.Value<bool>() ?? false;
                var contentArr = resObj?["content"] as JArray;
                if (contentArr != null)
                {
                    var sb = new StringBuilder();
                    foreach (var item in contentArr.OfType<JObject>())
                    {
                        string text = item["text"]?.ToString();
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(text);
                        }
                    }
                    return new ToolResponse { IsError = isError, Output = sb.ToString() };
                }

                return new ToolResponse { IsError = isError, Output = resObj?.ToString() ?? "" };
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"MCP tool error: {ex.Message}" };
            }
        }

        private async Task<JObject> SendRequestAsync(string method, JObject @params, CancellationToken ct)
        {
            if (_disposed || _process == null || _process.HasExited) return null;

            int id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            var payload = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params
            };

            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _stdin.WriteLineAsync(payload.ToString(Formatting.None)).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }

                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                    var delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
                    var completed = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
                    if (completed == tcs.Task)
                    {
                        return await tcs.Task.ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                _pending.TryRemove(id, out _);
            }
            return null;
        }

        private async Task SendNotificationAsync(string method, JObject @params, CancellationToken ct)
        {
            if (_disposed || _process == null || _process.HasExited) return;
            var payload = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = @params
            };

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stdin.WriteLineAsync(payload.ToString(Formatting.None)).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                var reader = _process.StandardOutput;
                while (!_cts.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        var obj = JObject.Parse(line);
                        if (obj["id"] != null && obj["id"].Type == JTokenType.Integer)
                        {
                            int id = obj["id"].Value<int>();
                            if (_pending.TryRemove(id, out var tcs))
                            {
                                tcs.TrySetResult(obj);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                foreach (var kvp in _pending)
                {
                    if (_pending.TryRemove(kvp.Key, out var tcs)) tcs.TrySetResult(null);
                }
            }
        }

        private async Task DrainStderrAsync()
        {
            try
            {
                var reader = _process.StandardError;
                while (!_cts.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                }
            }
            catch { }
        }

        private static string QuoteArg(string arg) =>
            string.IsNullOrEmpty(arg) ? "\"\"" : (arg.Contains(" ") && !arg.StartsWith("\"") ? $"\"{arg}\"" : arg);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _stdin?.Dispose(); } catch { }
            try
            {
                if (_process != null && !_process.HasExited) _process.Kill();
                _process?.Dispose();
            }
            catch { }
            _cts.Dispose();
            _writeLock.Dispose();
        }
    }

    internal sealed class McpToolAdapter : IAgentTool
    {
        private readonly McpServerConnection _connection;
        private readonly string _rawToolName;

        public string Name { get; }
        public string Description { get; }
        public string ParameterSchema { get; }

        public McpToolAdapter(McpServerConnection connection, string serverName, string rawToolName, string description, string parameterSchema)
        {
            _connection = connection;
            _rawToolName = rawToolName;
            string safeServer = new string(serverName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            string safeTool = new string(rawToolName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            Name = $"mcp_{safeServer}_{safeTool}";
            Description = description;
            ParameterSchema = parameterSchema;
        }

        public Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct) =>
            _connection.CallToolAsync(_rawToolName, args, ct);
    }
}
