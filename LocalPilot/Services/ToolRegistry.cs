using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalPilot.Models;
using Microsoft.VisualStudio.Shell;
using Community.VisualStudio.Toolkit;

namespace LocalPilot.Services
{
    /// <summary>
    /// Interface for all agent-runnable tools.
    /// </summary>
    public interface IAgentTool
    {
        string Name { get; }
        string Description { get; }
        string ParameterSchema { get; } // JSON Schema description

        Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct);
    }

    /// <summary>
    /// Registry for all available agent tools.
    /// This service provides safe, workspace-aware interfaces to file and shell actions.
    /// </summary>
    public class ToolRegistry
    {
        private readonly Dictionary<string, IAgentTool> _tools = new Dictionary<string, IAgentTool>();
        public string WorkspaceRoot { get; set; } = string.Empty;
        public string ActiveDocumentPath { get; set; } = string.Empty;

        public ToolRegistry()
        {
            // Register default tools
            RegisterTool(new ReadFileTool(this));
            RegisterTool(new WriteFileTool(this));
            RegisterTool(new ListDirTool(this));
            RegisterTool(new RunTerminalTool(this));
            RegisterTool(new GrepTool(this));
            RegisterTool(new ReplaceTextTool(this));
            RegisterTool(new EditLinesTool(this));
            RegisterTool(new ListErrorsTool(this));
            RegisterTool(new DeleteFileTool(this));
            RegisterTool(new RenameSymbolTool(this));
            RegisterTool(new RunTestsTool(this));
            RegisterTool(new TraceDependencyTool(this));
            RegisterTool(new AnalyzeImpactTool(this));

            // Tool Aliases
            var writeTool = _tools["write_file"];
            _tools["write_to_file"] = writeTool;
            _tools["create_file"] = writeTool;

            var replaceTool = _tools["replace_text"];
            _tools["replace_file_content"] = replaceTool;
        }

        public void RegisterTool(IAgentTool tool)
        {
            _tools[tool.Name] = tool;
        }

        public void RegisterMcpTools(IEnumerable<IAgentTool> mcpTools)
        {
            foreach (var key in _tools.Keys.Where(k => k.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _tools.Remove(key);
            }
            if (mcpTools == null) return;
            foreach (var tool in mcpTools)
            {
                if (tool != null && !string.IsNullOrEmpty(tool.Name))
                    _tools[tool.Name] = tool;
            }
        }

        public static bool IsMcpToolReadOnly(string name)
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
                return false;
            string lower = name.ToLowerInvariant();
            return lower.Contains("_get_") || lower.Contains("_find_") || lower.Contains("_search_") ||
                   lower.Contains("_list_") || lower.Contains("_read_") || lower.Contains("_query_") ||
                   lower.Contains("_trace_") || lower.Contains("_analyze_") || lower.Contains("_explain_") ||
                   lower.Contains("_path");
        }

        public IEnumerable<IAgentTool> GetAllTools() => _tools.Values;

        public bool HasTool(string name) => !string.IsNullOrEmpty(name) && _tools.ContainsKey(name);

        /// <summary>
        /// Generates tool definitions in Ollama's native format for the /api/chat tools parameter.
        /// This enables structured tool calling — Ollama returns tool_calls as JSON objects,
        /// not embedded in text, eliminating all parsing/nudging issues.
        /// </summary>
        public List<OllamaToolDefinition> GetOllamaToolDefinitions(bool essentialOnly = false, IEnumerable<string> allowedToolNames = null)
        {
            var definitions = new List<OllamaToolDefinition>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            HashSet<string> filterNames = null;
            if (allowedToolNames != null)
            {
                filterNames = new HashSet<string>(allowedToolNames, StringComparer.OrdinalIgnoreCase);
            }

            var essentialToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "read_file", "replace_text", "edit_lines", "write_file", "grep_search", "list_files", "list_dir"
            };
            
            // 🚀 DETERMINISTIC ORDER: Alphabetical sorting guarantees 100% byte-for-byte identical tool payload for KV-cache hits
            var sortedTools = _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

            foreach (var tool in sortedTools)
            {
                if (filterNames != null && !filterNames.Contains(tool.Name)) continue;
                if (filterNames == null && essentialOnly && !essentialToolNames.Contains(tool.Name)) continue;
                if (!seenNames.Add(tool.Name)) continue;

                // 🚀 LEAN SCHEMA IN FAST MODE: Compact descriptions to save 400-600 tokens of prefill
                string desc = tool.Description;
                if (essentialOnly)
                {
                    if (tool.Name == "read_file") desc = "Read file contents.";
                    else if (tool.Name == "replace_text") desc = "Replace a block of text in a file with new text.";
                    else if (tool.Name == "edit_lines") desc = "Replace or insert lines by 1-based line numbers (start_line..end_line). Set end_line = start_line - 1 to insert.";
                    else if (tool.Name == "write_file") desc = "Write content to a file.";
                    else if (tool.Name == "grep_search") desc = "Search pattern across workspace files.";
                }

                var def = new OllamaToolDefinition
                {
                    Type = "function",
                    Function = new OllamaFunctionDefinition
                    {
                        Name = tool.Name,
                        Description = desc,
                        Parameters = ParseParameterSchema(tool.ParameterSchema)
                    }
                };
                definitions.Add(def);
            }

            return definitions;
        }

        /// <summary>
        /// Parses our simple parameter schema strings (e.g. '{ "path": "string" }') 
        /// into Ollama's JSON Schema format.
        /// </summary>
        private OllamaParameterDefinition ParseParameterSchema(string schema)
        {
            var paramDef = new OllamaParameterDefinition
            {
                Type = "object",
                Properties = new Dictionary<string, OllamaPropertyDefinition>(),
                Required = new List<string>()
            };

            if (string.IsNullOrEmpty(schema) || schema == "{}") return paramDef;

            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(schema);

                // Standard JSON Schema (e.g. MCP inputSchema with "properties" object)
                if (obj["properties"] is Newtonsoft.Json.Linq.JObject propsObj)
                {
                    foreach (var prop in propsObj.Properties())
                    {
                        var pObj = prop.Value as Newtonsoft.Json.Linq.JObject;
                        string pType = pObj?["type"]?.ToString() ?? "string";
                        string pDesc = pObj?["description"]?.ToString() ?? $"The {prop.Name} parameter";
                        paramDef.Properties[prop.Name] = new OllamaPropertyDefinition
                        {
                            Type = pType,
                            Description = pDesc
                        };
                    }
                    if (obj["required"] is Newtonsoft.Json.Linq.JArray reqArr)
                    {
                        foreach (var r in reqArr)
                        {
                            string reqName = r?.ToString();
                            if (!string.IsNullOrEmpty(reqName)) paramDef.Required.Add(reqName);
                        }
                    }
                    return paramDef;
                }

                foreach (var prop in obj.Properties())
                {
                    string val = prop.Value?.ToString() ?? "string";
                    bool isOptional = val.Contains("(optional)");
                    string propType = val.Replace("(optional)", "").Trim();

                    string schemaType = "string";
                    if (propType == "integer") schemaType = "integer";
                    else if (propType == "boolean") schemaType = "boolean";

                    paramDef.Properties[prop.Name] = new OllamaPropertyDefinition
                    {
                        Type = schemaType,
                        Description = $"The {prop.Name} parameter"
                    };
                    
                    if (!isOptional)
                    {
                        paramDef.Required.Add(prop.Name);
                    }
                }
            }
            catch
            {
                LocalPilotLogger.Log($"[ToolRegistry] Failed to parse parameter schema: {schema}");
            }

            return paramDef;
        }

        public async Task<ToolResponse> ExecuteToolAsync(string name, Dictionary<string, object> args, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(name) || !_tools.TryGetValue(name, out var tool))
            {
                return new ToolResponse { IsError = true, Output = $"Tool '{name ?? "(null)"}' not found." };
            }

            try
            {
                return await tool.ExecuteAsync(args, ct);
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"Execution failed: {ex.Message}" };
            }
        }

        /// <summary>
        /// Reads live file content from the Visual Studio editor buffer if open, otherwise from disk.
        /// </summary>
        public async Task<string> ReadLiveFileAsync(string path)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var docView = await VS.Documents.GetDocumentViewAsync(path);
            if (docView?.TextBuffer != null)
            {
                return docView.TextBuffer.CurrentSnapshot.GetText();
            }
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        /// <summary>
        /// Writes updated content through the Visual Studio editor buffer if open, otherwise to disk,
        /// and synchronizes the Roslyn workspace.
        /// </summary>
        public async Task WriteLiveFileAsync(string path, string newContent)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var docView = await VS.Documents.GetDocumentViewAsync(path);
            if (docView?.TextBuffer != null)
            {
                using (var edit = docView.TextBuffer.CreateEdit())
                {
                    edit.Replace(0, docView.TextBuffer.CurrentSnapshot.Length, newContent);
                    edit.Apply();
                }
            }
            else
            {
                File.WriteAllText(path, newContent);
            }

            var roslyn = SymbolIndexService.Instance.GetRoslynProvider();
            if (roslyn != null) await roslyn.SynchronizeDocumentAsync(path);
        }

        /// <summary>
        /// Validates in-memory C# syntax before committing an edit; returns null if no new syntax errors were introduced.
        /// </summary>
        public static string ValidateCSharpSyntax(string originalContent, string newContent)
        {
            try
            {
                var oldErrors = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(originalContent ?? "")
                    .GetDiagnostics()
                    .Count(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);

                var newErrorDiags = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(newContent ?? "")
                    .GetDiagnostics()
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    .ToList();

                if (newErrorDiags.Count > oldErrors)
                {
                    var first = newErrorDiags.First();
                    var line = first.Location.GetLineSpan().StartLinePosition.Line + 1;
                    return $"Line {line}: {first.GetMessage()}";
                }
            }
            catch { }
            return null;
        }

        public string ResolvePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return WorkspaceRoot;

            // 🚀 SANITIZATION: LLMs sometimes wrap paths in quotes or backticks
            path = path.Trim('\"', '\'', '`', ' ', '\t', '\n', '\r');

            // 🛡️ SECURITY GUARD: Block access to internal metadata
            if (IsInternalMetadata(path))
            {
                throw new UnauthorizedAccessException($"Access to internal metadata directory '.localpilot' is restricted. Please target source files in the project instead.");
            }

            try
            {
                // 1. Already absolute and exists: use as-is
                if (Path.IsPathRooted(path) && File.Exists(path)) return path;

                // 2. Try matching and resolving relative to active document
                if (!string.IsNullOrEmpty(ActiveDocumentPath))
                {
                    string activeFileName = Path.GetFileName(ActiveDocumentPath);
                    string targetFileName = Path.GetFileName(path);
                    
                    if (string.Equals(activeFileName, targetFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        return ActiveDocumentPath;
                    }
                    
                    string activeDir = Path.GetDirectoryName(ActiveDocumentPath);
                    if (!string.IsNullOrEmpty(activeDir))
                    {
                        string relativeToActive = Path.Combine(activeDir, path);
                        if (File.Exists(relativeToActive))
                        {
                            return relativeToActive;
                        }
                    }
                }

                // 3. Try relative to workspace root
                string combined = Path.IsPathRooted(path) ? path : Path.Combine(WorkspaceRoot ?? "", path);
                if (File.Exists(combined)) return combined;

                // 4. Fuzzy fallback: search workspace for a file with the same name.
                if (!string.IsNullOrEmpty(WorkspaceRoot) && Directory.Exists(WorkspaceRoot))
                {
                    string fileName = Path.GetFileName(path);
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        try
                        {
                            var matches = Directory.GetFiles(WorkspaceRoot, fileName, SearchOption.AllDirectories)
                                .Where(f => !f.Contains("\\.git\\") && !f.Contains("\\bin\\") && !f.Contains("\\obj\\") && !f.Contains("\\.localpilot\\"))
                                .ToList();

                            if (matches.Count == 1)
                            {
                                LocalPilotLogger.Log($"[ResolvePath] Fuzzy matched '{path}' -> '{matches[0]}'");
                                return matches[0];
                            }
                            else if (matches.Count > 1)
                            {
                                // Prioritize file closest to/matching the active document's directory hierarchy
                                if (!string.IsNullOrEmpty(ActiveDocumentPath))
                                {
                                    string activeDir = Path.GetDirectoryName(ActiveDocumentPath);
                                    var closestMatch = matches.FirstOrDefault(m => m.StartsWith(activeDir, StringComparison.OrdinalIgnoreCase));
                                    if (closestMatch != null)
                                    {
                                        LocalPilotLogger.Log($"[ResolvePath] Multi-match fuzzy matched (closest to active) '{path}' -> '{closestMatch}'");
                                        return closestMatch;
                                    }
                                }
                                
                                // Default to the first match instead of falling back to a non-existent root path
                                LocalPilotLogger.Log($"[ResolvePath] Multi-match fuzzy matched (first match) '{path}' -> '{matches[0]}'");
                                return matches[0];
                            }
                        }
                        catch { }
                    }
                }

                return combined;
            }
            catch (ArgumentException)
            {
                // This happens if the path contains illegal characters.
                // We'll return the input as-is and let the downstream tool handle the "File Not Found" gracefully
                // rather than crashing the whole agent loop.
                return path;
            }
        }

        private bool IsInternalMetadata(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var pathLower = path.ToLowerInvariant();
            return pathLower.Contains(Path.DirectorySeparatorChar + ".localpilot") || 
                   pathLower.Contains(Path.AltDirectorySeparatorChar + ".localpilot") ||
                   pathLower.StartsWith(".localpilot");
        }
    }

    // ── Concrete Tool Implementations ──────────────────────────────────────────
    public class ReadFileTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public ReadFileTool(ToolRegistry registry) => _registry = registry;

        public string Name => "read_file";
        public string Description => "Read the full contents of a file at an absolute path.";
        public string ParameterSchema => "{ \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null) 
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            
            try
            {
                // Enterprise Sync: Check if file is open in editor for the 'most fresh' content
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var docView = await VS.Documents.GetDocumentViewAsync(path);
                if (docView?.TextBuffer != null)
                {
                    return new ToolResponse { Output = docView.TextBuffer.CurrentSnapshot.GetText() };
                }

                if (!File.Exists(path)) return new ToolResponse { IsError = true, Output = $"File not found: {path}" };
                var text = File.ReadAllText(path);
                return new ToolResponse { Output = text };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = ex.Message }; }
        }
    }

    public class WriteFileTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public WriteFileTool(ToolRegistry registry) => _registry = registry;

        public string Name => "write_file";
        public string Description => "Writes content to a file. Overwrites if file exists. Creates directories if needed. Also ensures the file is part of the Visual Studio project.";
        public string ParameterSchema => "{ \"path\": \"string\", \"content\": \"string\", \"overwrite (optional)\": \"boolean\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
            {
                if (!args.TryGetValue("TargetFile", out pathObj) || pathObj == null)
                {
                    if (!args.TryGetValue("file", out pathObj) || pathObj == null)
                    {
                        return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };
                    }
                }
            }
            
            if (!args.TryGetValue("content", out var contentObj) || contentObj == null)
            {
                if (!args.TryGetValue("CodeContent", out contentObj) || contentObj == null)
                {
                    if (!args.TryGetValue("new_text", out contentObj) || contentObj == null)
                    {
                        return new ToolResponse { IsError = true, Output = "Missing 'content' argument." };
                    }
                }
            }

            // 🚀 By default, write_file overwrites. Permission check gates file modification.
            bool overwrite = true;
            if (args.TryGetValue("overwrite", out var overwriteObj) && overwriteObj != null)
            {
                if (overwriteObj is bool b) overwrite = b;
                else if (bool.TryParse(overwriteObj.ToString(), out bool pb)) overwrite = pb;
                else if (int.TryParse(overwriteObj.ToString(), out int pi)) overwrite = pi != 0;
            }

            var path = _registry.ResolvePath(pathObj.ToString());
            var content = contentObj.ToString();

            try
            {
                bool exists = File.Exists(path);
                if (exists && !overwrite)
                {
                    return new ToolResponse { IsError = true, Output = $"Error: File already exists at '{path}' and overwrite was set to false." };
                }

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                bool isNew = !exists;

                // Enterprise Sync: If open in editor, write through buffer to allow UNDO and see changes immediately
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var docView = await VS.Documents.GetDocumentViewAsync(path);
                if (docView?.TextBuffer != null)
                {
                    using (var edit = docView.TextBuffer.CreateEdit())
                    {
                        edit.Replace(0, docView.TextBuffer.CurrentSnapshot.Length, content);
                        edit.Apply();
                    }
                }
                else
                {
                    File.WriteAllText(path, content);
                }

                // Modern VS Integration: Add to project if new and in a legacy project model
                if (isNew)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    var project = await VS.Solutions.GetActiveProjectAsync();
                    if (project != null)
                    {
                        await project.AddExistingFilesAsync(path);
                    }
                }

                // 🛡️ WORKSPACE SYNC: Ensure Roslyn sees this non-native edit
                var roslyn = SymbolIndexService.Instance.GetRoslynProvider();
                if (roslyn != null) await roslyn.SynchronizeDocumentAsync(path);

                return new ToolResponse { Output = isNew ? "File created and added to project successfully." : "File updated successfully (overwritten)." };
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"FileSystem error: {ex.Message}" };
            }
        }
    }

    public class ListDirTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public ListDirTool(ToolRegistry registry) => _registry = registry;

        public string Name => "list_directory";
        public string Description => "Lists the child files and directories of a path.";
        public string ParameterSchema => "{ \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            if (!Directory.Exists(path)) return new ToolResponse { IsError = true, Output = $"Directory not found: {path}" };

            var entries = Directory.GetFileSystemEntries(path)
                .Where(e => !e.Contains(Path.DirectorySeparatorChar + ".localpilot") && !e.EndsWith(".localpilot"))
                .ToList();
            return new ToolResponse { Output = string.Join("\n", entries) };
        }
    }

    public class RunTerminalTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public RunTerminalTool(ToolRegistry registry) => _registry = registry;

        public string Name => "run_terminal";
        public string Description => "Run a shell command on the host system within the workspace using cmd.exe. Use for non-interactive commands only (e.g., dotnet build, git status).";
        public string ParameterSchema => "{ \"command\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("command", out var cmdObj) || cmdObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'command' argument." };

            var command = cmdObj.ToString();
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c {command}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = string.IsNullOrEmpty(_registry.WorkspaceRoot) 
                        ? AppDomain.CurrentDomain.BaseDirectory 
                        : _registry.WorkspaceRoot
                };

                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    // Read stdout and stderr concurrently to avoid pipe deadlock
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();

                    // 300-second timeout to prevent hung processes from blocking the agent
                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(300));
                        var completedTask = await Task.WhenAny(
                            Task.WhenAll(outputTask, errorTask),
                            Task.Delay(Timeout.Infinite, timeoutCts.Token)
                        );
                    }

                    if (!process.HasExited)
                    {
                        try { process.Kill(); } catch { }
                        return new ToolResponse { IsError = true, Output = $"Command timed out after 300 seconds and was killed." };
                    }

                    string output = await outputTask;
                    string error = await errorTask;

                    return new ToolResponse 
                    { 
                        Output = string.IsNullOrEmpty(error) ? output : $"Output:\n{output}\nErrors:\n{error}" 
                    };
                }
            }
            catch (OperationCanceledException)
            {
                return new ToolResponse { IsError = true, Output = "Command was cancelled." };
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"Process error: {ex.Message}" };
            }
        }
    }

    public class GrepTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public GrepTool(ToolRegistry registry) => _registry = registry;
        public string Name => "grep_search";
        public string Description => "Search for a string pattern in all files within a directory recursively.";
        public string ParameterSchema => "{ \"pattern\": \"string\", \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("pattern", out var patternObj) || patternObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'pattern' argument." };

            var pattern = patternObj.ToString();
            var rawPath = args.ContainsKey("path") ? args["path"].ToString() : _registry.WorkspaceRoot;
            var path = _registry.ResolvePath(rawPath);

            try
            {
                return await Task.Run(() =>
                {
                    var matches = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    int matchCount = 0;
                    var excludedFolders = new[] { ".git", ".vs", "bin", "obj", "node_modules", ".gemini", ".localpilot" };
                    var binaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ".dll", ".exe", ".pdb", ".png", ".jpg", ".jpeg", ".gif", ".ico",
                        ".vsix", ".zip", ".7z", ".bin", ".woff", ".woff2", ".ttf", ".eot", ".pdf"
                    };

                    var fileList = File.Exists(path)
                        ? new List<string> { path }
                        : SafeEnumerateFiles(path, excludedFolders, binaryExts);

                    const int MaxMatches = 200;
                    const long MaxFileSizeBytes = 2 * 1024 * 1024; // 2MB cap per file

                    Parallel.ForEach(
                        fileList,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount), CancellationToken = ct },
                        (file, loopState) =>
                        {
                            if (ct.IsCancellationRequested || Volatile.Read(ref matchCount) >= MaxMatches)
                            {
                                loopState.Stop();
                                return;
                            }

                            try
                            {
                                var fileInfo = new FileInfo(file);
                                if (fileInfo.Length > MaxFileSizeBytes) return;

                                int lineNumber = 0;
                                foreach (var line in File.ReadLines(file))
                                {
                                    lineNumber++;
                                    if (ct.IsCancellationRequested || Volatile.Read(ref matchCount) >= MaxMatches)
                                    {
                                        loopState.Stop();
                                        return;
                                    }

                                    if (line.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        int newCount = Interlocked.Increment(ref matchCount);
                                        if (newCount > MaxMatches)
                                        {
                                            loopState.Stop();
                                            return;
                                        }
                                        matches.Enqueue($"{file}:{lineNumber}: {line.Trim()}");
                                    }
                                }
                            }
                            catch { }
                        });

                    if (!matches.IsEmpty)
                    {
                        return new ToolResponse { Output = string.Join("\n", matches.Take(MaxMatches)) };
                    }

                    return new ToolResponse { Output = "No matches found. Try using find_definitions if searching for a specific class or method." };
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new ToolResponse { IsError = true, Output = "Search cancelled." };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = $"Search failed: {ex.Message}" }; }
        }

        private static List<string> SafeEnumerateFiles(string rootPath, string[] excludedFolders, HashSet<string> binaryExts)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath)) return results;

            var excludedSet = new HashSet<string>(excludedFolders, StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push(rootPath);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        if (!binaryExts.Contains(Path.GetExtension(file)))
                            results.Add(file);
                    }
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (!string.IsNullOrEmpty(name) && !excludedSet.Contains(name))
                            stack.Push(sub);
                    }
                }
                catch { }
            }
            return results;
        }
    }

    public class ReplaceTextTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public ReplaceTextTool(ToolRegistry registry) => _registry = registry;
        public string Name => "replace_text";
        public string Description => "Replace a specific block of text in a file. The 'path' MUST be a specific FILE (e.g., Program.cs), not a directory. The 'old_text' MUST match the file content EXACTLY.";
        public string ParameterSchema => "{ \"path\": \"string\", \"old_text\": \"string\", \"new_text\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
            {
                if (!args.TryGetValue("TargetFile", out pathObj) || pathObj == null)
                    args.TryGetValue("file", out pathObj);
            }
            if (pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            if (!args.TryGetValue("old_text", out var oldObj) || oldObj == null)
                args.TryGetValue("target_text", out oldObj);
            if (oldObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'old_text' argument." };

            if (!args.TryGetValue("new_text", out var newObj) || newObj == null)
            {
                if (!args.TryGetValue("replacement_text", out newObj) || newObj == null)
                {
                    if (!args.TryGetValue("ReplacementContent", out newObj) || newObj == null)
                        args.TryGetValue("content", out newObj);
                }
            }
            if (newObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'new_text' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            var oldText = oldObj.ToString();
            var newText = newObj.ToString();

            try
            {
                // CRITICAL: Always read from the VS buffer first (live content),
                // not from disk (stale content). This matches what ReadFileTool does.
                string content = null;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var docView = await VS.Documents.GetDocumentViewAsync(path);
                if (docView?.TextBuffer != null)
                {
                    content = docView.TextBuffer.CurrentSnapshot.GetText();
                    LocalPilotLogger.Log($"[ReplaceText] Reading from VS buffer: {path}");
                }
                else if (File.Exists(path))
                {
                    content = File.ReadAllText(path);
                    LocalPilotLogger.Log($"[ReplaceText] Reading from disk: {path}");
                }
                else
                {
                    return new ToolResponse { IsError = true, Output = $"File not found: {path}" };
                }
                
                string newContent = null;

                // 1. Exact match
                if (content.Contains(oldText))
                {
                    bool oldIsId = System.Text.RegularExpressions.Regex.IsMatch(oldText, @"^[A-Za-z_]\w*$");
                    bool newIsId = System.Text.RegularExpressions.Regex.IsMatch(newText, @"^[A-Za-z_]\w*$");
                    if (oldIsId && newIsId)
                    {
                        var pattern = $@"\b{System.Text.RegularExpressions.Regex.Escape(oldText)}\b";
                        newContent = System.Text.RegularExpressions.Regex.Replace(content, pattern, newText);
                    }
                    else
                    {
                        newContent = content.Replace(oldText, newText);
                    }
                }
                // 2. Line-ending normalized match (\r\n vs \n)
                else if (content.Replace("\r\n", "\n").Contains(oldText.Replace("\r\n", "\n")))
                {
                    bool isCrlf = content.Contains("\r\n");
                    string normContent = content.Replace("\r\n", "\n");
                    string normOld = oldText.Replace("\r\n", "\n");
                    string normNew = newText.Replace("\r\n", "\n");
                    string replaced = normContent.Replace(normOld, normNew);
                    newContent = isCrlf ? replaced.Replace("\n", "\r\n") : replaced;
                    LocalPilotLogger.Log($"[ReplaceText] Matched '{path}' using line-ending normalization.");
                }
                // 3. Regex whitespace-agnostic match
                else
                {
                    string escapedOld = System.Text.RegularExpressions.Regex.Escape(oldText);
                    string pattern = System.Text.RegularExpressions.Regex.Replace(escapedOld, @"\s+", @"\s+");
                    var match = System.Text.RegularExpressions.Regex.Match(content, pattern);

                    if (match.Success)
                    {
                        var regex = new System.Text.RegularExpressions.Regex(pattern);
                        newContent = regex.Replace(content, (newText ?? "").Replace("$", "$$"), 1);
                        LocalPilotLogger.Log($"[ReplaceText] Fuzzy match found for '{path}' using regex fallback.");
                    }
                    else
                    {
                        // 4. Line-by-line trimmed comparison (matches multi-line blocks ignoring indentation)
                        var contentLines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                        var oldLines = oldText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                                              .Select(l => l.Trim())
                                              .ToList();

                        int matchLineStart = -1;
                        if (oldLines.Count > 0)
                        {
                            for (int i = 0; i <= contentLines.Length - oldLines.Count; i++)
                            {
                                bool allMatch = true;
                                for (int j = 0; j < oldLines.Count; j++)
                                {
                                    if (contentLines[i + j].Trim() != oldLines[j])
                                    {
                                        allMatch = false;
                                        break;
                                    }
                                }
                                if (allMatch)
                                {
                                    matchLineStart = i;
                                    break;
                                }
                            }
                        }

                        if (matchLineStart >= 0)
                        {
                            var listLines = contentLines.ToList();
                            listLines.RemoveRange(matchLineStart, oldLines.Count);
                            listLines.Insert(matchLineStart, newText);
                            string sep = content.Contains("\r\n") ? "\r\n" : "\n";
                            newContent = string.Join(sep, listLines);
                            LocalPilotLogger.Log($"[ReplaceText] Matched '{path}' using line-by-line trimmed comparison at line {matchLineStart + 1}.");
                        }
                        else
                        {
                            // 5. Intelligent Fallback: Insert before closing brace of class
                            // If the model intended to add a new method/member but old_text had slight variation
                            int lastClosingBrace = content.LastIndexOf('}');
                            if (lastClosingBrace > 0)
                            {
                                int insertPos = lastClosingBrace;
                                int prevClosingBrace = content.Substring(0, lastClosingBrace).LastIndexOf('}');
                                if (prevClosingBrace > 0 && content.Contains("namespace "))
                                {
                                    insertPos = prevClosingBrace;
                                }

                                string indentation = "        ";
                                string formattedNew = "\n" + indentation + newText.Trim().Replace("\n", "\n" + indentation) + "\n";
                                newContent = content.Insert(insertPos, formattedNew);
                                LocalPilotLogger.Log($"[ReplaceText] Resilient Fallback: Appended code before class closing brace in '{path}'.");
                            }
                            else
                            {
                                return new ToolResponse { IsError = true, Output = $"Error: Could not find the specified text in '{path}'. Please ensure 'old_text' matches the file content." };
                            }
                        }
                    }
                }

                // In-memory Roslyn syntax check for C# files before touching the editor buffer
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    string syntaxError = ToolRegistry.ValidateCSharpSyntax(content, newContent);
                    if (syntaxError != null)
                        return new ToolResponse { IsError = true, Output = $"Syntax error in edit (file not modified): {syntaxError}" };
                }

                // Enterprise Sync: If open in editor, write through buffer
                await _registry.WriteLiveFileAsync(path, newContent);

                return new ToolResponse { Output = $"Successfully updated {path}." };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = ex.Message }; }
        }
    }

    /// <summary>
    /// Line-numbered file editor: replaces or inserts lines by 1-based line numbers,
    /// cutting output tokens by ~40-50% compared to repeating old_text in JSON.
    /// </summary>
    public class EditLinesTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public EditLinesTool(ToolRegistry registry) => _registry = registry;
        public string Name => "edit_lines";
        public string Description => "Replace or insert code by 1-based line numbers. Set end_line = start_line - 1 to insert before start_line without deleting existing lines.";
        public string ParameterSchema => "{ \"path\": \"string\", \"start_line\": \"integer\", \"end_line\": \"integer\", \"new_text\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
            {
                if (!args.TryGetValue("TargetFile", out pathObj) || pathObj == null)
                    args.TryGetValue("file", out pathObj);
            }
            if (pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            if (!args.TryGetValue("start_line", out var startObj) || !int.TryParse(startObj?.ToString(), out int startLine))
                return new ToolResponse { IsError = true, Output = "Missing or invalid 'start_line' integer argument." };

            if (!args.TryGetValue("end_line", out var endObj) || !int.TryParse(endObj?.ToString(), out int endLine))
                return new ToolResponse { IsError = true, Output = "Missing or invalid 'end_line' integer argument." };

            if (!args.TryGetValue("new_text", out var newObj) || newObj == null)
            {
                if (!args.TryGetValue("content", out newObj) || newObj == null)
                    args.TryGetValue("replacement_text", out newObj);
            }
            if (newObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'new_text' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            var newText = newObj.ToString();

            try
            {
                string content = await _registry.ReadLiveFileAsync(path);
                if (content == null)
                    return new ToolResponse { IsError = true, Output = $"File not found: {path}" };

                string sep = content.Contains("\r\n") ? "\r\n" : "\n";
                var lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();

                if (startLine < 1 || startLine > lines.Count + 1)
                    return new ToolResponse { IsError = true, Output = $"Invalid start_line {startLine} (file has {lines.Count} lines)." };

                if (endLine < startLine - 1 || endLine > lines.Count)
                    return new ToolResponse { IsError = true, Output = $"Invalid end_line {endLine} for start_line {startLine} (file has {lines.Count} lines)." };

                int removeCount = endLine - startLine + 1;
                if (removeCount > 0)
                {
                    lines.RemoveRange(startLine - 1, removeCount);
                }

                if (!string.IsNullOrEmpty(newText))
                {
                    var insertLines = newText.Replace("\r\n", "\n").Split('\n');
                    lines.InsertRange(startLine - 1, insertLines);
                }

                string newContent = string.Join(sep, lines);

                // In-memory Roslyn syntax check for C# files before touching the editor buffer
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    string syntaxError = ToolRegistry.ValidateCSharpSyntax(content, newContent);
                    if (syntaxError != null)
                        return new ToolResponse { IsError = true, Output = $"Syntax error in edit (file not modified): {syntaxError}" };
                }

                await _registry.WriteLiveFileAsync(path, newContent);
                LocalPilotLogger.Log($"[EditLines] Updated {path} (lines {startLine}..{endLine}).");
                return new ToolResponse { Output = $"Successfully updated {path} (lines {startLine}..{endLine})." };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = ex.Message }; }
        }
    }

    public class ListErrorsTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public ListErrorsTool(ToolRegistry registry) => _registry = registry;
        public string Name => "list_errors";
        public string Description => "Lists all current build errors and warnings from the Visual Studio Error List.";
        public string ParameterSchema => "{}";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            try
            {
                var output = await SymbolIndexService.Instance.GetDiagnosticsAsync(ct);
                return new ToolResponse { Output = output ?? "No errors found." };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = ex.Message }; }
        }
    }

    public class DeleteFileTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public DeleteFileTool(ToolRegistry registry) => _registry = registry;
        public string Name => "delete_file";
        public string Description => "Deletes a file permanently from the file system.";
        public string ParameterSchema => "{ \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());

            try
            {
                // Try the VS-native way first (handles closing Windows and Project sync)
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try
                {
                    var dte = Package.GetGlobalService(typeof(global::EnvDTE.DTE)) as global::EnvDTE.DTE;
                    if (dte?.Solution != null)
                    {
                        var item = dte.Solution.FindProjectItem(path);
                        if (item != null)
                        {
                            item.Delete();
                            return new ToolResponse { Output = $"Successfully deleted {path} (via Project Item)." };
                        }
                    }
                }
                catch (Exception ex)
                {
                    LocalPilotLogger.Log($"[DeleteFile] VS Project deletion failed, falling back to FS: {ex.Message}");
                }

                if (!File.Exists(path))
                {
                    return new ToolResponse { IsError = true, Output = $"File not found: {path}" };
                }

                File.Delete(path);
                return new ToolResponse { Output = $"Successfully deleted {path} (via Filesystem)." };
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"Failed to delete file: {ex.Message}" };
            }
        }
    }

    public class RenameSymbolTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public RenameSymbolTool(ToolRegistry registry) => _registry = registry;
        public string Name => "rename_symbol";
        public string Description => "Renames a symbol project-wide using Roslyn. The 'path' MUST be a specific file. YOU MUST RUN 'read_file' FIRST to get the current correct line and column numbers before calling this tool.";
        public string ParameterSchema => "{ \"path\": \"string\", \"line\": \"integer\", \"column\": \"integer\", \"new_name\": \"string\", \"old_name\": \"string (optional)\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };
            if (!args.TryGetValue("line", out var lineObj) || lineObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'line' argument." };
            if (!args.TryGetValue("column", out var colObj) || colObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'column' argument." };
            if (!args.TryGetValue("new_name", out var nameObj) || nameObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'new_name' argument." };

            string oldName = args.TryGetValue("old_name", out var oldObj) ? oldObj?.ToString() : null;

            var path = _registry.ResolvePath(pathObj.ToString());
            var line = Convert.ToInt32(lineObj);
            var col = Convert.ToInt32(colObj);
            var newName = nameObj.ToString();

            try
            {
                // 🚀 SEMANTIC WARM-UP: Ensure the file is 'known' to the VS workspace cache before refactoring
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await VS.Documents.OpenAsync(path);

                // 🚀 NATIVE LSP REFACTORING (Roslyn)
                // This replaces the unreliable DTE UI-based rename with project-wide semantic renaming.
                var result = await SymbolIndexService.Instance.RenameSymbolAsync(path, line, col, newName, oldName, ct);
                
                if (result.StartsWith("Error") || result.Contains("failed"))
                {
                    return new ToolResponse { IsError = true, Output = result };
                }
                
                return new ToolResponse { Output = result };
            }
            catch (Exception ex) { return new ToolResponse { IsError = true, Output = $"Rename failed: {ex.Message}" }; }
        }
    }

    public class RunTestsTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public RunTestsTool(ToolRegistry registry) => _registry = registry;
        public string Name => "run_tests";
        public string Description => "Runs all unit tests in the solution using 'dotnet test' and returns the pass/fail results. Use this to verify that your code changes didn't break anything.";
        public string ParameterSchema => "{ }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            var root = _registry.WorkspaceRoot;
            if (string.IsNullOrEmpty(root)) return new ToolResponse { IsError = true, Output = "Workspace root not found." };

            string cmd = "dotnet";
            string argStr = "test --verbosity quiet";

            // 🧠 AUTO-DETECT TOOLCHAIN
            if (File.Exists(Path.Combine(root, "package.json")))
            {
                cmd = "npm.cmd"; // Windows specific
                argStr = "test";
            }
            else if (File.Exists(Path.Combine(root, "go.mod")))
            {
                cmd = "go";
                argStr = "test ./...";
            }
            else if (File.Exists(Path.Combine(root, "pyproject.toml")) || File.Exists(Path.Combine(root, "requirements.txt")))
            {
                cmd = "pytest";
                argStr = "";
            }
            else
            {
                var testDlls = Directory.EnumerateFiles(root, "*Tests.dll", SearchOption.AllDirectories)
                    .Where(p => p.IndexOf($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) >= 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string vsTest = FindVsTestConsole();
                if (testDlls.Count > 0 && !string.IsNullOrEmpty(vsTest))
                {
                    cmd = vsTest;
                    argStr = string.Join(" ", testDlls.Select(d => $"\"{d}\""));
                }
            }

            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = cmd,
                    Arguments = argStr,
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var proc = System.Diagnostics.Process.Start(startInfo))
                {
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    var allStreamsTask = Task.WhenAll(stdoutTask, stderrTask);

                    if (await Task.WhenAny(allStreamsTask, Task.Delay(300000, ct)) != allStreamsTask)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        return new ToolResponse { IsError = true, Output = $"{cmd} timed out after 300 seconds." };
                    }

                    await allStreamsTask;
                    string output = await stdoutTask;
                    string error = await stderrTask;
                    proc.WaitForExit(5000);

                    if (proc.ExitCode != 0)
                    {
                        return new ToolResponse { IsError = true, Output = $"Tests failed ({cmd} Exit Code {proc.ExitCode}):\n{output}\n{error}" };
                    }
                    return new ToolResponse { Output = $"Tests passed successfully using {cmd}!\n{output}" };
                }
            }
            catch (Exception ex)
            {
                return new ToolResponse { IsError = true, Output = $"Failed to execute {cmd}: {ex.Message}. Ensure the tool is installed in your PATH." };
            }
        }

        private static string FindVsTestConsole()
        {
            string[] vsRoots =
            {
                @"C:\Program Files\Microsoft Visual Studio\18",
                @"C:\Program Files\Microsoft Visual Studio\2022",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019"
            };
            string[] editions = { "Enterprise", "Professional", "Community", "BuildTools" };
            foreach (var vsRoot in vsRoots)
            {
                foreach (var ed in editions)
                {
                    string candidate = Path.Combine(vsRoot, ed, @"Common7\IDE\CommonExtensions\Microsoft\TestWindow\vstest.console.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }
    }
    public class TraceDependencyTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public TraceDependencyTool(ToolRegistry registry) => _registry = registry;
        public string Name => "trace_dependency";
        public string Description => "Finds end-to-end dependencies for a file (e.g., UI Component -> API Endpoint -> .NET Controller). Use this for cross-language navigation.";
        public string ParameterSchema => "{ \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            var graph = NexusService.Instance.GetGraph();
            
            var node = graph.Nodes.FirstOrDefault(n => n.FilePath != null && n.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (node == null) return new ToolResponse { Output = "No dependency mapping found for this file in the Nexus graph." };

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Dependencies for {node.Name} ({node.Type}):");

            // Outgoing edges
            var outgoing = graph.Edges.Where(e => e.FromId == node.Id).ToList();
            if (outgoing.Any())
            {
                sb.AppendLine("\nDirect dependencies (Calls/DependsOn):");
                foreach (var edge in outgoing)
                {
                    var target = graph.Nodes.FirstOrDefault(n => n.Id == edge.ToId);
                    sb.AppendLine($" - {target?.Name ?? edge.ToId} ({target?.Type.ToString() ?? "Unknown"}) {(string.IsNullOrEmpty(edge.Description) ? "" : ": " + edge.Description)}");
                    
                    // Trace one more level (e.g. Endpoint -> Controller)
                    var subEdges = graph.Edges.Where(e => e.FromId == edge.ToId).ToList();
                    foreach (var sub in subEdges)
                    {
                        var subTarget = graph.Nodes.FirstOrDefault(n => n.Id == sub.ToId);
                        sb.AppendLine($"   └─ {subTarget?.Name ?? sub.ToId} ({subTarget?.Type.ToString() ?? "Unknown"})");
                    }
                }
            }

            // Incoming edges
            var incoming = graph.Edges.Where(e => e.ToId == node.Id).ToList();
            if (incoming.Any())
            {
                sb.AppendLine("\nDepended on by (Consumed by):");
                foreach (var edge in incoming)
                {
                    var source = graph.Nodes.FirstOrDefault(n => n.Id == edge.FromId);
                    sb.AppendLine($" - {source?.Name ?? edge.FromId} ({source?.Type.ToString() ?? "Unknown"})");
                }
            }

            return new ToolResponse { Output = sb.ToString() };
        }
    }

    public class AnalyzeImpactTool : IAgentTool
    {
        private readonly ToolRegistry _registry;
        public AnalyzeImpactTool(ToolRegistry registry) => _registry = registry;
        public string Name => "analyze_impact";
        public string Description => "Calculates the 'blast radius' of a change to a file. Shows all affected components and services across the entire stack.";
        public string ParameterSchema => "{ \"path\": \"string\" }";

        public async Task<ToolResponse> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct)
        {
            if (!args.TryGetValue("path", out var pathObj) || pathObj == null)
                return new ToolResponse { IsError = true, Output = "Missing 'path' argument." };

            var path = _registry.ResolvePath(pathObj.ToString());
            var graph = NexusService.Instance.GetGraph();
            
            var node = graph.Nodes.FirstOrDefault(n => n.FilePath != null && n.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (node == null) return new ToolResponse { Output = "No impact mapping found for this file." };

            var affected = new HashSet<string>();
            var queue = new Queue<string>();
            queue.Enqueue(node.Id);

            // Simple BFS to find all upstream dependants
            while (queue.Count > 0)
            {
                var currentId = queue.Dequeue();
                var dependants = graph.Edges.Where(e => e.ToId == currentId).Select(e => e.FromId);
                foreach (var depId in dependants)
                {
                    if (affected.Add(depId))
                    {
                        queue.Enqueue(depId);
                    }
                }
            }

            if (affected.Count == 0) return new ToolResponse { Output = "Low Impact: No direct upstream dependants found for this file." };

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"CRITICAL IMPACT ANALYSIS for {node.Name}:");
            sb.AppendLine($"Total Affected Components/Services: {affected.Count}");
            
            foreach (var id in affected)
            {
                var n = graph.Nodes.FirstOrDefault(nodeObj => nodeObj.Id == id);
                sb.AppendLine($" - [{(n?.Language ?? "??")}] {n?.Name ?? id} ({n?.Type.ToString() ?? "Unknown"})");
            }

            return new ToolResponse { Output = sb.ToString() };
        }
    }
}
