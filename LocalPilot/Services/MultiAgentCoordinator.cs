using LocalPilot.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPilot.Services
{
    /// <summary>
    /// Hardware-aware 3-stage multi-agent pipeline (/team):
    /// 1. Explorer (parallel on Cloud/High-VRAM, sequential on Mid-Local, deterministic zero-LLM on Constrained/4GB GPUs)
    /// 2. Coder (focused isolated context using Explorer brief)
    /// 3. Verifier (Roslyn diagnostics & test/build check)
    /// </summary>
    public sealed class MultiAgentCoordinator
    {
        private readonly ILlmService _llm;
        private readonly ToolRegistry _toolRegistry;
        private readonly ProjectContextService _projectContext;
        private readonly ProjectMapService _projectMap;

        public MultiAgentCoordinator(
            ILlmService llm,
            ToolRegistry toolRegistry,
            ProjectContextService projectContext,
            ProjectMapService projectMap)
        {
            _llm = llm;
            _toolRegistry = toolRegistry;
            _projectContext = projectContext;
            _projectMap = projectMap;
        }

        public async Task RunTeamTaskAsync(
            string goal,
            string solutionPath,
            string model,
            double? measuredTokPerSec,
            Action<AgentStatus, string> onStatus,
            Action<ToolCallRequest> onToolPending,
            Action<ToolCallRequest, ToolResponse> onToolCompleted,
            Action<string> onFragment,
            Action<string> onCompleted,
            Action<Dictionary<string, (string original, string improved)>> onModsPending,
            Action<string> onPerfWarning,
            Func<ToolCallRequest, Task<bool>> requestPermission,
            CancellationToken ct)
        {
            var (tier, reason) = await HardwareProfileService.Instance.ResolveTierAsync(model, measuredTokPerSec, ct).ConfigureAwait(false);
            LocalPilotLogger.Log($"[MultiAgent] Tier={tier}: {reason}", LogCategory.Agent);
            onStatus?.Invoke(AgentStatus.Thinking, $"Team mode ({tier}): {reason}");

            // ── STAGE 1: EXPLORER ───────────────────────────────────────────────
            onStatus?.Invoke(AgentStatus.Thinking, "Explorer scanning relevant files & symbols...");
            string explorerBrief;
            if (tier == HardwareExecutionTier.ConstrainedLocal)
            {
                explorerBrief = await RunDeterministicExplorerAsync(goal, solutionPath, ct).ConfigureAwait(false);
            }
            else if (tier == HardwareExecutionTier.CloudOrHighVram)
            {
                var symbolTask = RunDeterministicExplorerAsync(goal, solutionPath, ct);
                var llmExplorerTask = RunLlmSubagentAsync(
                    roleInstruction: "You are the Explorer sub-agent. Use read-only tools (grep_search, list_dir, read_file) to locate the exact files, classes, and line numbers relevant to the goal. Return ONLY a concise bulleted brief (<= 300 words).",
                    prompt: goal,
                    model: model,
                    onToolPending: onToolPending,
                    onToolCompleted: onToolCompleted,
                    ct: ct);

                await Task.WhenAll(symbolTask, llmExplorerTask).ConfigureAwait(false);
                explorerBrief = CombineBriefs(await symbolTask, await llmExplorerTask);
            }
            else
            {
                // MidLocal: run deterministic scan + sequential LLM explorer (no overlapping GPU calls)
                string det = await RunDeterministicExplorerAsync(goal, solutionPath, ct).ConfigureAwait(false);
                string llmExp = await RunLlmSubagentAsync(
                    roleInstruction: "You are the Explorer sub-agent. Quickly verify relevant files using grep_search/read_file and return a concise brief (<= 250 words).",
                    prompt: $"{goal}\n\nInitial clues:\n{det}",
                    model: model,
                    onToolPending: onToolPending,
                    onToolCompleted: onToolCompleted,
                    ct: ct).ConfigureAwait(false);
                explorerBrief = CombineBriefs(det, llmExp);
            }

            if (ct.IsCancellationRequested) return;

            // ── STAGE 2: CODER ──────────────────────────────────────────────────
            onStatus?.Invoke(AgentStatus.Thinking, "Coder applying changes using Explorer brief...");
            var coder = new AgentOrchestrator(_llm, _toolRegistry, _projectContext, _projectMap);
            coder.OnStatusUpdate += onStatus;
            coder.OnToolCallPending += onToolPending;
            coder.OnToolCallCompleted += onToolCompleted;
            coder.OnMessageFragment += onFragment;
            coder.OnMessageCompleted += onCompleted;
            coder.OnTurnModificationsPending += onModsPending;
            coder.OnPerformanceWarning += onPerfWarning;
            coder.RequestPermissionAsync = requestPermission;

            var coderHistory = new List<ChatMessage>();
            await coder.RunTaskAsync(
                taskDescription: goal,
                messages: coderHistory,
                ct: ct,
                modelOverride: model,
                contextOverride: explorerBrief).ConfigureAwait(false);

            if (ct.IsCancellationRequested) return;

            // ── STAGE 3: VERIFIER ───────────────────────────────────────────────
            onStatus?.Invoke(AgentStatus.Thinking, "Verifier checking Roslyn diagnostics...");
            string diagnostics = await SymbolIndexService.Instance.GetDiagnosticsAsync(ct).ConfigureAwait(false);
            bool diagClean = string.IsNullOrWhiteSpace(diagnostics);
            if (!diagClean)
            {
                string diagNotice = $"\n\n> [!WARNING]\n> **Verifier detected remaining build errors:**\n```\n{(diagnostics.Length > 800 ? diagnostics.Substring(0, 800) + "..." : diagnostics)}\n```";
                onFragment?.Invoke(diagNotice);
            }
            else if (!string.IsNullOrEmpty(solutionPath))
            {
                string slnDir = Path.GetDirectoryName(solutionPath);
                bool hasTests = !string.IsNullOrEmpty(slnDir) &&
                    Directory.EnumerateFiles(slnDir, "*Tests*.csproj", SearchOption.AllDirectories).Any();

                if (hasTests)
                {
                    onStatus?.Invoke(AgentStatus.Thinking, "Verifier running automated tests...");
                    var testRes = await _toolRegistry.ExecuteToolAsync("run_tests", new Dictionary<string, object>(), ct).ConfigureAwait(false);
                    string testOut = testRes?.Output ?? string.Empty;
                    if (testOut.Length > 600) testOut = testOut.Substring(0, 600) + "...";
                    string badge = testRes != null && !testRes.IsError
                        ? "\n\n> [!NOTE]\n> **Verifier:** ✓ Roslyn Diagnostics Clean · ✓ Tests Passed"
                        : $"\n\n> [!WARNING]\n> **Verifier:** ✓ Roslyn Diagnostics Clean · ✕ Tests Failed\n```\n{testOut}\n```";
                    onFragment?.Invoke(badge);
                }
                else
                {
                    onFragment?.Invoke("\n\n> [!NOTE]\n> **Verifier:** ✓ Roslyn Diagnostics Clean");
                }
            }
        }

        private async Task<string> RunDeterministicExplorerAsync(string goal, string solutionPath, CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.AppendLine("### Deterministic Explorer Brief");

            try
            {
                if (!string.IsNullOrEmpty(solutionPath) && ExternalGraphService.Instance.TryLoadForSolution(solutionPath))
                {
                    string graphSlice = ExternalGraphService.Instance.QueryNeighborhoodSummary(goal, maxChars: 700);
                    if (!string.IsNullOrEmpty(graphSlice)) sb.AppendLine(graphSlice);
                }

                var keywords = (goal ?? "")
                    .Split(new[] { ' ', '.', '(', ')', '[', ']', '<', '>', ',', ';', ':', '!', '?', '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(w => w.Length >= 4 && char.IsUpper(w[0]) && !w.All(char.IsUpper))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(4)
                    .ToList();

                using (var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    lookupCts.CancelAfter(3000);
                    var defTasks = keywords.Select(async kw =>
                    {
                        try
                        {
                            var defs = await SymbolIndexService.Instance.FindDefinitionsAsync(kw, lookupCts.Token).ConfigureAwait(false);
                            if (defs != null && defs.Any())
                            {
                                var d = defs.First();
                                return $"- Symbol `{kw}` ({d.Kind}) -> `{d.FilePath}:{d.Line}`";
                            }
                        }
                        catch (OperationCanceledException) { }
                        return null;
                    }).ToArray();

                    Task<ToolResponse> grepTask = keywords.Count > 0
                        ? _toolRegistry.ExecuteToolAsync("grep_search", new Dictionary<string, object> { ["pattern"] = keywords[0] }, ct)
                        : Task.FromResult<ToolResponse>(null);

                    var allDefsTask = Task.WhenAll(defTasks);
                    await Task.WhenAll(allDefsTask, grepTask).ConfigureAwait(false);

                    foreach (var line in await allDefsTask.ConfigureAwait(false))
                    {
                        if (!string.IsNullOrEmpty(line)) sb.AppendLine(line);
                    }

                    var grepRes = await grepTask.ConfigureAwait(false);
                    if (grepRes != null && !grepRes.IsError && !string.IsNullOrWhiteSpace(grepRes.Output))
                    {
                        var lines = grepRes.Output.Split('\n').Take(8);
                        sb.AppendLine("- Grep hits:");
                        foreach (var l in lines) sb.AppendLine("  " + l.Trim());
                    }
                }
            }
            catch { }

            string res = sb.ToString();
            return res.Length > 1500 ? res.Substring(0, 1500) + "\n... [truncated]" : res;
        }

        private async Task<string> RunLlmSubagentAsync(
            string roleInstruction,
            string prompt,
            string model,
            Action<ToolCallRequest> onToolPending,
            Action<ToolCallRequest, ToolResponse> onToolCompleted,
            CancellationToken ct)
        {
            var history = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = roleInstruction },
                new ChatMessage { Role = "user", Content = prompt }
            };

            var readOnlyTools = _toolRegistry.GetOllamaToolDefinitions(
                essentialOnly: true,
                allowedToolNames: new[] { "grep_search", "read_file", "list_dir" });

            var opts = new OllamaOptions
            {
                Temperature = 0.1,
                NumCtx = 4096,
                NumPredict = 512,
                RequestTimeoutSeconds = 90
            };

            var finalText = new StringBuilder();
            for (int turn = 0; turn < 3 && !ct.IsCancellationRequested; turn++)
            {
                finalText.Clear();
                var toolCalls = new List<ToolCallRequest>();

                await foreach (var chunk in _llm.StreamChatWithToolsAsync(model, history, readOnlyTools, opts, ct).ConfigureAwait(false))
                {
                    if (chunk.IsTextToken) finalText.Append(chunk.TextToken);
                    else if (chunk.IsToolCall)
                    {
                        toolCalls.Add(new ToolCallRequest { Name = chunk.ToolName, Arguments = chunk.ToolArguments });
                    }
                }

                string text = finalText.ToString();
                history.Add(new ChatMessage { Role = "assistant", Content = text });

                if (toolCalls.Count == 0) break;

                foreach (var tc in toolCalls)
                {
                    if (ct.IsCancellationRequested) break;
                    onToolPending?.Invoke(tc);
                    var res = await _toolRegistry.ExecuteToolAsync(tc.Name, tc.Arguments, ct).ConfigureAwait(false);
                    onToolCompleted?.Invoke(tc, res);

                    string outStr = res?.Output ?? "";
                    if (outStr.Length > 1200) outStr = outStr.Substring(0, 1200) + "\n... [truncated]";
                    history.Add(new ChatMessage { Role = "tool", Content = outStr });
                }
            }

            string brief = finalText.ToString().Trim();
            return brief.Length > 1200 ? brief.Substring(0, 1200) + "..." : brief;
        }

        private static string CombineBriefs(string deterministic, string llmBrief)
        {
            if (string.IsNullOrWhiteSpace(llmBrief)) return deterministic;
            if (string.IsNullOrWhiteSpace(deterministic)) return llmBrief;
            return $"{deterministic}\n\n### Explorer Agent Findings\n{llmBrief}";
        }
    }
}
