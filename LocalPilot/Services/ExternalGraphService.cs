using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LocalPilot.Services
{
    public sealed class ExternalGraphNode
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Type { get; set; }
        public string FilePath { get; set; }
        public int Line { get; set; }
        public string Community { get; set; }
    }

    public sealed class ExternalGraphEdge
    {
        public string Source { get; set; }
        public string Target { get; set; }
        public string Relation { get; set; }
        public string Confidence { get; set; }
    }

    /// <summary>
    /// Reads standard Node-Link JSON / JGF code graphs (e.g. graphify-out/graph.json,
    /// .localpilot/graph.json) and serves token-budgeted 1-2 hop neighborhood slices.
    /// </summary>
    public sealed class ExternalGraphService
    {
        public static ExternalGraphService Instance { get; } = new ExternalGraphService();

        private readonly object _lock = new object();
        private string _loadedPath;
        private DateTime _loadedWriteUtc;
        private Dictionary<string, ExternalGraphNode> _nodes = new Dictionary<string, ExternalGraphNode>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<ExternalGraphEdge>> _outgoing = new Dictionary<string, List<ExternalGraphEdge>>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<ExternalGraphEdge>> _incoming = new Dictionary<string, List<ExternalGraphEdge>>(StringComparer.OrdinalIgnoreCase);

        private ExternalGraphService() { }

        public bool HasGraph
        {
            get { lock (_lock) return _nodes.Count > 0; }
        }

        public (IReadOnlyList<ExternalGraphNode> Nodes, IReadOnlyList<ExternalGraphEdge> Edges) GetSnapshot()
        {
            lock (_lock)
            {
                var nodes = _nodes.Values.ToList();
                var edges = _outgoing.Values.SelectMany(list => list).ToList();
                return (nodes, edges);
            }
        }

        public bool TryLoadForSolution(string solutionRoot)
        {
            if (string.IsNullOrEmpty(solutionRoot) || !Directory.Exists(solutionRoot)) return false;

            string[] candidates =
            {
                Path.Combine(solutionRoot, "graphify-out", "graph.json"),
                Path.Combine(solutionRoot, ".localpilot", "graph.json"),
                Path.Combine(solutionRoot, "graph.json")
            };

            string found = candidates.FirstOrDefault(File.Exists);
            if (found == null) return false;

            try
            {
                DateTime writeUtc = File.GetLastWriteTimeUtc(found);
                lock (_lock)
                {
                    if (string.Equals(_loadedPath, found, StringComparison.OrdinalIgnoreCase) && writeUtc == _loadedWriteUtc)
                    {
                        return _nodes.Count > 0;
                    }
                }

                string json = File.ReadAllText(found);
                var root = JObject.Parse(json);

                var newNodes = new Dictionary<string, ExternalGraphNode>(StringComparer.OrdinalIgnoreCase);
                var newOut = new Dictionary<string, List<ExternalGraphEdge>>(StringComparer.OrdinalIgnoreCase);
                var newIn = new Dictionary<string, List<ExternalGraphEdge>>(StringComparer.OrdinalIgnoreCase);

                if (root["nodes"] is JArray nodesArr)
                {
                    foreach (var n in nodesArr.OfType<JObject>())
                    {
                        string id = n["id"]?.ToString();
                        if (string.IsNullOrEmpty(id)) continue;

                        newNodes[id] = new ExternalGraphNode
                        {
                            Id = id,
                            Label = n["label"]?.ToString() ?? n["name"]?.ToString() ?? id,
                            Type = n["type"]?.ToString() ?? n["kind"]?.ToString() ?? "Symbol",
                            FilePath = n["file"]?.ToString() ?? n["file_path"]?.ToString() ?? n["source_file"]?.ToString() ?? "",
                            Line = n["line"]?.Value<int?>() ?? 0,
                            Community = n["community"]?.ToString() ?? ""
                        };
                    }
                }

                // Support both NetworkX/Graphify ("links") and JGF ("edges")
                var edgesArr = (root["links"] as JArray) ?? (root["edges"] as JArray);
                if (edgesArr != null)
                {
                    foreach (var e in edgesArr.OfType<JObject>())
                    {
                        string src = e["source"]?.ToString() ?? e["from"]?.ToString();
                        string dst = e["target"]?.ToString() ?? e["to"]?.ToString();
                        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst)) continue;

                        var edge = new ExternalGraphEdge
                        {
                            Source = src,
                            Target = dst,
                            Relation = e["relation"]?.ToString() ?? e["type"]?.ToString() ?? e["label"]?.ToString() ?? "RELATED",
                            Confidence = e["confidence"]?.ToString() ?? ""
                        };

                        if (!newOut.TryGetValue(src, out var outList)) newOut[src] = outList = new List<ExternalGraphEdge>();
                        outList.Add(edge);

                        if (!newIn.TryGetValue(dst, out var inList)) newIn[dst] = inList = new List<ExternalGraphEdge>();
                        inList.Add(edge);
                    }
                }

                lock (_lock)
                {
                    _loadedPath = found;
                    _loadedWriteUtc = writeUtc;
                    _nodes = newNodes;
                    _outgoing = newOut;
                    _incoming = newIn;
                }

                LocalPilotLogger.Log($"[ExternalGraph] Loaded {newNodes.Count} nodes from {found}.", LogCategory.Context);
                return newNodes.Count > 0;
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError($"[ExternalGraph] Failed to parse {found}", ex, LogCategory.Context);
                return false;
            }
        }

        /// <summary>
        /// Builds a compact 1-2 hop architectural slice (~200-300 tokens) for symbols mentioned in the prompt.
        /// </summary>
        public string QueryNeighborhoodSummary(string taskDescription, int maxChars = 1100)
        {
            if (string.IsNullOrWhiteSpace(taskDescription)) return null;

            lock (_lock)
            {
                if (_nodes.Count == 0) return null;

                var keywords = taskDescription
                    .Split(new[] { ' ', '.', '(', ')', '[', ']', '<', '>', ',', ';', ':', '!', '?', '/', '\\', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(w => w.Length >= 3)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(10)
                    .ToList();

                if (keywords.Count == 0) return null;

                var seedNodes = _nodes.Values
                    .Where(n => keywords.Any(k =>
                        (n.Label?.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (n.FilePath?.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)))
                    .Take(4)
                    .ToList();

                if (seedNodes.Count == 0) return null;

                var sb = new StringBuilder();
                sb.AppendLine("## KNOWLEDGE GRAPH CONTEXT (1-2 Hop Neighborhood)");

                var seenEdges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var seed in seedNodes)
                {
                    if (sb.Length >= maxChars) break;
                    string loc = !string.IsNullOrEmpty(seed.FilePath) ? $" ({seed.FilePath}{(seed.Line > 0 ? $":{seed.Line}" : "")})" : "";
                    sb.AppendLine($"* {seed.Label} [{seed.Type}]{loc}");

                    if (_outgoing.TryGetValue(seed.Id, out var outs))
                    {
                        foreach (var e in outs.Take(5))
                        {
                            string key = $"{e.Source}->{e.Target}:{e.Relation}";
                            if (!seenEdges.Add(key)) continue;
                            string targetLabel = _nodes.TryGetValue(e.Target, out var tn) ? tn.Label : e.Target;
                            sb.AppendLine($"  --{e.Relation}--> {targetLabel}");
                            if (sb.Length >= maxChars) break;
                        }
                    }

                    if (_incoming.TryGetValue(seed.Id, out var ins))
                    {
                        foreach (var e in ins.Take(4))
                        {
                            string key = $"{e.Source}->{e.Target}:{e.Relation}";
                            if (!seenEdges.Add(key)) continue;
                            string srcLabel = _nodes.TryGetValue(e.Source, out var sn) ? sn.Label : e.Source;
                            sb.AppendLine($"  <--{e.Relation}-- {srcLabel}");
                            if (sb.Length >= maxChars) break;
                        }
                    }
                }

                string result = sb.ToString();
                if (result.Length > maxChars) result = result.Substring(0, maxChars) + "\n... [graph truncated]";
                return result;
            }
        }
    }
}
