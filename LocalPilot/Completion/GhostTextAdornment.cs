using System;
using Microsoft.VisualStudio.Text.Editor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LocalPilot.Completion
{
    /// <summary>
    /// Renders the Copilot-style "ghost text" suggestion inline in the editor.
    /// The text is overlaid as a WPF TextBlock adornment at the caret position.
    /// The user accepts it with Tab, dismisses with Escape (handled by
    /// the completion keyboard command filter).
    /// </summary>
    public class GhostTextAdornment
    {
        private readonly IWpfTextView _view;
        private readonly IAdornmentLayer _layer;
        private UIElement _ghostElement;
        private string _pendingCompletion;

        private static readonly Brush GhostBrush = new SolidColorBrush(Color.FromArgb(0x90, 0x9B, 0x8F, 0xFB));
        private static readonly Brush HintBgBrush = new SolidColorBrush(Color.FromArgb(0xB0, 0x25, 0x25, 0x30));
        private static readonly Brush HintFgBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xC0, 0xC0, 0xD0));

        static GhostTextAdornment()
        {
            GhostBrush.Freeze();
            HintBgBrush.Freeze();
            HintFgBrush.Freeze();
        }

        public string PendingCompletion => _pendingCompletion;

        public GhostTextAdornment(IWpfTextView view)
        {
            _view  = view;
            _layer = view.GetAdornmentLayer("LocalPilotGhostText");
        }

        public void ShowGhost(string completionText)
        {
            if (string.IsNullOrEmpty(completionText)) return;
            _pendingCompletion = completionText;

            // Remove previous ghost
            _layer.RemoveAllAdornments();

            var caretPos  = _view.Caret.Position.BufferPosition;
            var caretLine = _view.GetTextViewLineContainingBufferPosition(caretPos);
            if (caretLine == null) return;

            double caretX = _view.Caret.Left;
            double caretY = caretLine.Top;

            var fontFamily = _view.FormattedLineSource?.DefaultTextProperties.Typeface.FontFamily ?? new FontFamily("Consolas");
            double fontSize = _view.FormattedLineSource?.DefaultTextProperties.FontRenderingEmSize ?? 13;

            var lines = completionText.Replace("\r\n", "\n").Split('\n');
            var panel = new StackPanel { IsHitTestVisible = false };

            // First line with subtle Tab/Esc micro-hint
            var firstRow = new StackPanel { Orientation = Orientation.Horizontal };
            firstRow.Children.Add(new TextBlock
            {
                Text = lines[0],
                Foreground = GhostBrush,
                FontFamily = fontFamily,
                FontSize = fontSize,
                VerticalAlignment = VerticalAlignment.Top
            });
            firstRow.Children.Add(new Border
            {
                Background = HintBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(10, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "Tab · Esc",
                    FontSize = 9.5,
                    Foreground = HintFgBrush
                }
            });
            panel.Children.Add(firstRow);

            // Render up to 5 additional lines below caret line
            int extraCount = Math.Min(lines.Length - 1, 5);
            for (int i = 1; i <= extraCount; i++)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = lines[i],
                    Foreground = GhostBrush,
                    FontFamily = fontFamily,
                    FontSize = fontSize,
                    Margin = new Thickness(caretLine.Left - caretX, 0, 0, 0)
                });
            }
            if (lines.Length - 1 > extraCount)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"… (+{lines.Length - 1 - extraCount} more lines)",
                    Foreground = HintFgBrush,
                    FontSize = 10,
                    Margin = new Thickness(caretLine.Left - caretX, 1, 0, 0)
                });
            }

            _ghostElement = panel;
            Canvas.SetLeft(_ghostElement, caretX);
            Canvas.SetTop(_ghostElement, caretY);

            _layer.AddAdornment(
                AdornmentPositioningBehavior.TextRelative,
                new Microsoft.VisualStudio.Text.SnapshotSpan(caretPos, 0),
                "ghost",
                _ghostElement,
                null);
        }

        public void HideGhost()
        {
            _pendingCompletion = null;
            _layer.RemoveAllAdornments();
        }
    }
}
