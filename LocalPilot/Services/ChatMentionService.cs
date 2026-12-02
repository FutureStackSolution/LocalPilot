using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPilot.Services
{
    public sealed class ChatAutocompleteItem
    {
        public string Icon { get; set; }
        public string Label { get; set; }
        public string Subtitle { get; set; }
        public string InsertText { get; set; }
    }

    /// <summary>
    /// Provides fast autocomplete suggestions for '/' slash commands and '@' context mentions,
    /// and resolves @mentions (@file, @errors, @diff) into compact deterministic prompt context.
    /// </summary>
    public static class ChatMentionService
    {
        private static readonly (string Cmd, string Desc)[] SlashCommands =
        {
            ("/team ", "Hardware-aware multi-agent pipeline (Explorer -> Coder -> Verifier)"),
            ("/explain ", "Explain selected code or symbol"),
            ("/fix ", "Diagnose and fix build errors or issues"),
            ("/refactor ", "Refactor selected code cleanly"),
            ("/review ", "Code review for bugs and security"),
            ("/test ", "Generate unit tests"),
            ("/doc ", "Generate XML / doc comments"),
            ("/map", "Refresh and summarize project structure")
        };

        private static readonly Regex MentionRegex = new Regex(@"@([A-Za-z0-9_.\-\\/]+)", RegexOptions.Compiled);

        public static List<ChatAutocompleteItem> GetSlashSuggestions(string query)
        {
            string q = (query ?? "").Trim();
            return SlashCommands
                .Where(c => string.IsNullOrEmpty(q) || c.Cmd.Trim().StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .Select(c => new ChatAutocompleteItem
                {
                    Icon = "\uE945",
                    Label = c.Cmd.Trim(),
                    Subtitle = c.Desc,
                    InsertText = c.Cmd
                })
                .ToList();
        }

        public static List<ChatAutocompleteItem> GetMentionSuggestions(string filter, string solutionRoot)
        {
            string f = (filter ?? "").Trim();
            var items = new List<ChatAutocompleteItem>();

            var builtins = new[]
            {
                ("@errors ", "Active Visual Studio Error List diagnostics", "\uE783"),
                ("@diff ", "Current Git working-tree diff summary", "\uE8AB")
            };

            foreach (var b in builtins)
            {
                if (string.IsNullOrEmpty(f) || b.Item1.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    items.Add(new ChatAutocompleteItem
                    {
                        Icon = b.Item3,
                        Label = b.Item1.Trim(),
                        Subtitle = b.Item2,
                        InsertText = b.Item1
                    });
                }
            }

            try
            {
                var graph = NexusService.Instance.GetGraph();
                if (graph?.Nodes != null)
                {
                    var files = graph.Nodes
                        .Where(n => !string.IsNullOrEmpty(n.FilePath))
                        .Select(n => n.FilePath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(p => string.IsNullOrEmpty(f) || Path.GetFileName(p).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                        .Take(8);

                    foreach (var file in files)
                    {
                        string name = Path.GetFileName(file);
                        string rel = (!string.IsNullOrEmpty(solutionRoot) && file.StartsWith(solutionRoot, StringComparison.OrdinalIgnoreCase))
                            ? file.Substring(solutionRoot.Length).TrimStart(Path.DirectorySeparatorChar)
                            : file;

                        items.Add(new ChatAutocompleteItem
                        {
                            Icon = "\uE8A5",
                            Label = "@" + name,
                            Subtitle = rel,
                            InsertText = "@" + name + " "
                        });
                    }
                }
            }
            catch { }

            return items.Take(10).ToList();
        }

        public static async Task<string> ResolveMentionsAsync(string taskDescription, string solutionRoot, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(taskDescription) || !taskDescription.Contains("@"))
                return null;

            var matches = MentionRegex.Matches(taskDescription);
            if (matches.Count == 0) return null;

            var uniqueTokens = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in matches)
            {
                string token = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(token) && seen.Add(token))
                {
                    uniqueTokens.Add(token);
                }
            }

            if (uniqueTokens.Count == 0) return null;

            var resolutionTasks = uniqueTokens.Select(async token =>
            {
                if (ct.IsCancellationRequested) return null;

                if (token.Equals("errors", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string diags = await SymbolIndexService.Instance.GetDiagnosticsAsync(ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(diags))
                        {
                            if (diags.Length > 1500) diags = diags.Substring(0, 1500) + "\n... [truncated]";
                            return $"## PINNED ERRORS (@errors)\n{diags}";
                        }
                    }
                    catch { }
                    return null;
                }

                if (token.Equals("diff", StringComparison.OrdinalIgnoreCase))
                {
                    string diff = await GetGitDiffAsync(solutionRoot, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(diff))
                    {
                        return $"## PINNED GIT DIFF (@diff)\n{diff}";
                    }
                    return null;
                }

                return await Task.Run(() =>
                {
                    string resolvedFile = ResolveMentionedFile(token, solutionRoot);
                    if (resolvedFile != null && File.Exists(resolvedFile))
                    {
                        try
                        {
                            string content = File.ReadAllText(resolvedFile);
                            if (resolvedFile.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            {
                                content = CodeSkeletonizer.SkeletonizeWithLineNumbers(content, taskDescription, -1);
                            }
                            if (content.Length > 3500) content = content.Substring(0, 3500) + "\n... [truncated]";
                            return $"## PINNED FILE (@{Path.GetFileName(resolvedFile)})\nPath: {resolvedFile}\n```\n{content}\n```";
                        }
                        catch { }
                    }
                    return null;
                }, ct).ConfigureAwait(false);
            }).ToArray();

            var resolvedSections = await Task.WhenAll(resolutionTasks).ConfigureAwait(false);
            var sb = new StringBuilder();
            foreach (var section in resolvedSections)
            {
                if (!string.IsNullOrWhiteSpace(section))
                {
                    sb.AppendLine(section);
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static string ResolveMentionedFile(string token, string solutionRoot)
        {
            try
            {
                var graph = NexusService.Instance.GetGraph();
                var node = graph?.Nodes?.FirstOrDefault(n =>
                    !string.IsNullOrEmpty(n.FilePath) &&
                    (Path.GetFileName(n.FilePath).Equals(token, StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileNameWithoutExtension(n.FilePath).Equals(token, StringComparison.OrdinalIgnoreCase)));
                if (node != null) return node.FilePath;

                if (!string.IsNullOrEmpty(solutionRoot) && Directory.Exists(solutionRoot))
                {
                    string direct = Path.Combine(solutionRoot, token);
                    if (File.Exists(direct)) return direct;
                }
            }
            catch { }
            return null;
        }

        private static async Task<string> GetGitDiffAsync(string root, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(Path.Combine(root, ".git")))
                return null;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = "diff --unified=2",
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return null;
                    var readTask = proc.StandardOutput.ReadToEndAsync();
                    if (await Task.WhenAny(readTask, Task.Delay(4000, ct)).ConfigureAwait(false) != readTask)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        return null;
                    }
                    string diff = await readTask.ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(diff)) return null;
                    return diff.Length > 2000 ? diff.Substring(0, 2000) + "\n... [diff truncated]" : diff;
                }
            }
            catch { return null; }
        }
    }
}
