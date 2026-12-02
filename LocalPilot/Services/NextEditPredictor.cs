using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPilot.Services
{
    public sealed class NextEditPrediction
    {
        public string TargetFilePath { get; set; }
        public int TargetLine { get; set; }
        public string SymbolName { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Predicts the next dependent file/line the developer or agent is likely to edit
    /// after modifying a file, using the external knowledge graph and Roslyn symbol index.
    /// </summary>
    public sealed class NextEditPredictor
    {
        public static NextEditPredictor Instance { get; } = new NextEditPredictor();

        private static readonly Regex IdentifierRegex = new Regex(@"\b([A-Z][A-Za-z0-9_]{2,})\b", RegexOptions.Compiled);

        private static readonly HashSet<string> NoiseIdentifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "String", "Int32", "Int64", "Boolean", "Double", "Decimal", "Object", "Void",
            "Task", "List", "Dictionary", "HashSet", "IEnumerable", "IReadOnlyList",
            "Exception", "ArgumentNullException", "InvalidOperationException",
            "Console", "Math", "Guid", "DateTime", "TimeSpan", "Path", "File", "Directory",
            "StringBuilder", "Enumerable", "CancellationToken", "Override", "Async", "True", "False", "Null"
        };

        private NextEditPredictor() { }

        public async Task<NextEditPrediction> PredictNextJumpAsync(
            string editedFilePath,
            string beforeContent,
            string afterContent,
            CancellationToken ct = default,
            string solutionRoot = null)
        {
            if (string.IsNullOrEmpty(editedFilePath) || ct.IsCancellationRequested)
                return null;

            string editedResolved = ResolveFilePath(editedFilePath, solutionRoot);
            var changedSymbols = ExtractChangedPascalSymbols(beforeContent, afterContent);

            // 1. Check ExternalGraphService for 1-hop dependent nodes in another file
            if (ExternalGraphService.Instance.HasGraph)
            {
                var (nodes, edges) = ExternalGraphService.Instance.GetSnapshot();
                var matchingNodeIds = new HashSet<string>(
                    nodes.Where(n =>
                        (!string.IsNullOrEmpty(n.FilePath) &&
                         IsSameFilePath(ResolveFilePath(n.FilePath, solutionRoot), editedResolved)) ||
                        changedSymbols.Contains(n.Label ?? string.Empty))
                    .Select(n => n.Id),
                    StringComparer.OrdinalIgnoreCase);

                var nodeById = new Dictionary<string, ExternalGraphNode>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in nodes)
                {
                    if (!string.IsNullOrEmpty(n.Id) && !nodeById.ContainsKey(n.Id))
                    {
                        nodeById[n.Id] = n;
                    }
                }

                foreach (var edge in edges)
                {
                    if (string.IsNullOrEmpty(edge.Source) || string.IsNullOrEmpty(edge.Target)) continue;

                    string neighborId = null;
                    if (matchingNodeIds.Contains(edge.Source)) neighborId = edge.Target;
                    else if (matchingNodeIds.Contains(edge.Target)) neighborId = edge.Source;

                    if (neighborId != null && nodeById.TryGetValue(neighborId, out var neighbor) &&
                        !string.IsNullOrEmpty(neighbor.FilePath))
                    {
                        string neighborResolved = ResolveFilePath(neighbor.FilePath, solutionRoot);
                        if (IsSameFilePath(neighborResolved, editedResolved)) continue;
                        if (!string.IsNullOrEmpty(solutionRoot) && !File.Exists(neighborResolved)) continue;

                        return new NextEditPrediction
                        {
                            TargetFilePath = neighborResolved,
                            TargetLine = Math.Max(1, neighbor.Line),
                            SymbolName = neighbor.Label ?? neighbor.Id,
                            Reason = $"Connected via '{edge.Relation ?? "dependency"}' to {Path.GetFileName(editedFilePath)}"
                        };
                    }
                }
            }

            // 2. Fallback to Roslyn SymbolIndexService for modified symbol definitions/callers
            foreach (var sym in changedSymbols.Take(3))
            {
                if (ct.IsCancellationRequested) break;
                var defs = await SymbolIndexService.Instance.FindDefinitionsAsync(sym, ct).ConfigureAwait(false);
                var externalDef = defs?.FirstOrDefault(d =>
                    !string.IsNullOrEmpty(d.FilePath) &&
                    !IsSameFilePath(ResolveFilePath(d.FilePath, solutionRoot), editedResolved));

                if (externalDef != null)
                {
                    string targetResolved = ResolveFilePath(externalDef.FilePath, solutionRoot);
                    return new NextEditPrediction
                    {
                        TargetFilePath = targetResolved,
                        TargetLine = Math.Max(1, externalDef.Line),
                        SymbolName = sym,
                        Reason = $"References or defines '{sym}' modified in {Path.GetFileName(editedFilePath)}"
                    };
                }
            }

            return null;
        }

        private static string ResolveFilePath(string path, string solutionRoot)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            try
            {
                if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
                if (!string.IsNullOrEmpty(solutionRoot)) return Path.GetFullPath(Path.Combine(solutionRoot, path));
                return path;
            }
            catch
            {
                return path;
            }
        }

        private static bool IsSameFilePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return string.Equals(a.Replace('/', '\\'), b.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
        }

        private static HashSet<string> ExtractChangedPascalSymbols(string beforeContent, string afterContent)
        {
            var beforeLines = new HashSet<string>((beforeContent ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            var afterLines = (afterContent ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in afterLines)
            {
                if (beforeLines.Contains(line)) continue;
                foreach (Match m in IdentifierRegex.Matches(line))
                {
                    string id = m.Groups[1].Value;
                    if (!NoiseIdentifiers.Contains(id)) symbols.Add(id);
                }
            }

            if (symbols.Count == 0 && !string.IsNullOrEmpty(afterContent))
            {
                foreach (Match m in IdentifierRegex.Matches(afterContent).Cast<Match>().Take(12))
                {
                    string id = m.Groups[1].Value;
                    if (!NoiseIdentifiers.Contains(id)) symbols.Add(id);
                }
            }

            return symbols;
        }
    }
}
