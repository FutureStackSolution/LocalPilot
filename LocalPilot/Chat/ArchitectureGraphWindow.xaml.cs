using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Community.VisualStudio.Toolkit;
using LocalPilot.Services;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Chat
{
    public partial class ArchitectureGraphWindow : Window
    {
        private readonly string _solutionRoot;
        private List<ExternalGraphNode> _allNodes = new List<ExternalGraphNode>();
        private List<ExternalGraphEdge> _allEdges = new List<ExternalGraphEdge>();
        private ExternalGraphNode _selectedNode;

        private bool _isClosed;

        public ArchitectureGraphWindow(string solutionRoot)
        {
            InitializeComponent();
            _solutionRoot = solutionRoot;
            Loaded += (s, e) => LoadGraphData();
            Closed += (s, e) => _isClosed = true;
        }

        private void LoadGraphData()
        {
            TxtStats.Text = "Loading graph...";
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var (nodes, edges) = await System.Threading.Tasks.Task.Run(() =>
                {
                    if (!string.IsNullOrEmpty(_solutionRoot))
                    {
                        ExternalGraphService.Instance.TryLoadForSolution(_solutionRoot);
                    }

                    if (ExternalGraphService.Instance.HasGraph)
                    {
                        var snap = ExternalGraphService.Instance.GetSnapshot();
                        return (snap.Nodes.ToList(), snap.Edges.ToList());
                    }

                    return (new List<ExternalGraphNode>(), new List<ExternalGraphEdge>());
                }).ConfigureAwait(false);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_isClosed) return;

                _allNodes = nodes;
                _allEdges = edges;
                ApplyFilter(TxtSearch?.Text ?? string.Empty);
            });
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter(TxtSearch.Text);
        }

        private void ApplyFilter(string query)
        {
            string q = (query ?? string.Empty).Trim();
            List<ExternalGraphNode> filteredNodes;
            if (string.IsNullOrEmpty(q))
            {
                filteredNodes = _allNodes.Take(60).ToList();
            }
            else
            {
                var directMatches = _allNodes.Where(n =>
                    (n.Label?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (n.FilePath?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (n.Community?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Take(30)
                    .ToList();

                var matchedIds = new HashSet<string>(directMatches.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
                var neighborIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var edge in _allEdges)
                {
                    if (matchedIds.Contains(edge.Source)) neighborIds.Add(edge.Target);
                    else if (matchedIds.Contains(edge.Target)) neighborIds.Add(edge.Source);
                }

                filteredNodes = directMatches
                    .Concat(_allNodes.Where(n => !matchedIds.Contains(n.Id) && neighborIds.Contains(n.Id)))
                    .Take(60)
                    .ToList();
            }

            LstNodes.ItemsSource = filteredNodes;
            TxtStats.Text = $"{_allNodes.Count} nodes · {_allEdges.Count} edges (showing {filteredNodes.Count})";
            RenderGraph(filteredNodes);
        }

        private void RenderGraph(List<ExternalGraphNode> visibleNodes)
        {
            GraphCanvas.Children.Clear();
            if (visibleNodes.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "No graph nodes loaded. Add graphify-out/graph.json or .localpilot/graph.json in your solution root.",
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    FontSize = 13
                };
                Canvas.SetLeft(empty, 32);
                Canvas.SetTop(empty, 32);
                GraphCanvas.Children.Add(empty);
                return;
            }

            double centerX = GraphCanvas.Width / 2.0;
            double centerY = GraphCanvas.Height / 2.0;
            double radius = Math.Min(centerX, centerY) - 110;
            var positions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < visibleNodes.Count; i++)
            {
                double angle = (2 * Math.PI * i) / Math.Max(1, visibleNodes.Count);
                double ringScale = (i % 2 == 0) ? 1.0 : 0.65;
                double x = centerX + Math.Cos(angle) * radius * ringScale;
                double y = centerY + Math.Sin(angle) * radius * ringScale;
                positions[visibleNodes[i].Id] = new Point(x, y);
            }

            var edgeBrush = new SolidColorBrush(Color.FromArgb(110, 129, 140, 248));
            foreach (var edge in _allEdges)
            {
                if (positions.TryGetValue(edge.Source, out Point p1) &&
                    positions.TryGetValue(edge.Target, out Point p2))
                {
                    var line = new Line
                    {
                        X1 = p1.X,
                        Y1 = p1.Y,
                        X2 = p2.X,
                        Y2 = p2.Y,
                        Stroke = edgeBrush,
                        StrokeThickness = 1.2
                    };
                    GraphCanvas.Children.Add(line);
                }
            }

            foreach (var node in visibleNodes)
            {
                Point p = positions[node.Id];
                bool isSelected = _selectedNode != null && string.Equals(_selectedNode.Id, node.Id, StringComparison.OrdinalIgnoreCase);

                var pill = new Border
                {
                    Background = new SolidColorBrush(isSelected ? Color.FromRgb(79, 70, 229) : Color.FromRgb(30, 30, 42)),
                    BorderBrush = new SolidColorBrush(isSelected ? Color.FromRgb(199, 210, 254) : Color.FromRgb(99, 102, 241)),
                    BorderThickness = new Thickness(isSelected ? 2 : 1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(10, 5, 10, 5),
                    Cursor = Cursors.Hand,
                    ToolTip = $"{node.Label}\n{node.FilePath}:{node.Line}",
                    Child = new TextBlock
                    {
                        Text = node.Label ?? node.Id,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White
                    }
                };

                pill.MouseLeftButtonDown += (s, e) =>
                {
                    SelectNode(node);
                    if (e.ClickCount == 2) OpenNodeFile(node);
                };

                Canvas.SetLeft(pill, p.X - 48);
                Canvas.SetTop(pill, p.Y - 14);
                GraphCanvas.Children.Add(pill);
            }
        }

        private void LstNodes_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (LstNodes.SelectedItem is ExternalGraphNode node)
            {
                SelectNode(node);
            }
        }

        private void LstNodes_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (LstNodes.SelectedItem is ExternalGraphNode node)
            {
                OpenNodeFile(node);
            }
        }

        private void SelectNode(ExternalGraphNode node)
        {
            _selectedNode = node;
            int outCount = _allEdges.Count(ed => string.Equals(ed.Source, node.Id, StringComparison.OrdinalIgnoreCase));
            int inCount = _allEdges.Count(ed => string.Equals(ed.Target, node.Id, StringComparison.OrdinalIgnoreCase));
            TxtSelectedInfo.Text = $"{node.Label} ({node.Type ?? "symbol"}) · {node.FilePath}:{node.Line} · {inCount} in / {outCount} out";
            BtnOpenFile.Visibility = !string.IsNullOrEmpty(node.FilePath) ? Visibility.Visible : Visibility.Collapsed;
            RenderGraph(LstNodes.ItemsSource as List<ExternalGraphNode> ?? _allNodes.Take(60).ToList());
        }

        private void BtnOpenFile_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedNode != null) OpenNodeFile(_selectedNode);
        }

        private void OpenNodeFile(ExternalGraphNode node)
        {
            if (node == null || string.IsNullOrEmpty(node.FilePath)) return;
            string fullPath = System.IO.Path.IsPathRooted(node.FilePath) || string.IsNullOrEmpty(_solutionRoot)
                ? node.FilePath
                : System.IO.Path.Combine(_solutionRoot, node.FilePath);

            if (!File.Exists(fullPath)) return;

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var docView = await VS.Documents.OpenAsync(fullPath);
                if (docView?.TextView != null && node.Line > 0)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    var snapshot = docView.TextView.TextSnapshot;
                    int zeroLine = Math.Min(Math.Max(0, node.Line - 1), Math.Max(0, snapshot.LineCount - 1));
                    var line = snapshot.GetLineFromLineNumber(zeroLine);
                    docView.TextView.Caret.MoveTo(line.Start);
                    docView.TextView.ViewScroller.EnsureSpanVisible(new Microsoft.VisualStudio.Text.SnapshotSpan(line.Start, line.End));
                }
            });
        }
    }
}
