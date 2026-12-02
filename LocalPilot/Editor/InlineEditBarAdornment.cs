using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalPilot.Models;
using LocalPilot.Services;
using LocalPilot.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace LocalPilot.Editor
{
    /// <summary>
    /// Defines the adornment layer for the floating Alt+I inline edit prompt bar.
    /// </summary>
    internal static class InlineEditBarAdornmentLayer
    {
        [Export(typeof(AdornmentLayerDefinition))]
        [Name("LocalPilotInlineEditBar")]
        [Order(After = PredefinedAdornmentLayers.Selection, Before = PredefinedAdornmentLayers.Caret)]
        [TextViewRole(PredefinedTextViewRoles.Editable)]
        public static AdornmentLayerDefinition EditorAdornmentLayer = null;
    }

    /// <summary>
    /// Listens for editable WPF text view creation and attaches the Alt+I inline edit bar manager.
    /// </summary>
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    [PartCreationPolicy(CreationPolicy.NonShared)]
    internal sealed class InlineEditBarAdornmentListener : IWpfTextViewCreationListener
    {
        [Import]
        internal ITextDocumentFactoryService TextDocumentFactoryService { get; set; }

        public void TextViewCreated(IWpfTextView textView)
        {
            if (textView == null) return;
            textView.Properties.GetOrCreateSingletonProperty(
                () => new InlineEditBarManager(textView, TextDocumentFactoryService));
        }
    }

    /// <summary>
    /// Manages the Cursor-style floating Alt+I inline edit prompt bar inside a Visual Studio editor view.
    /// </summary>
    public sealed class InlineEditBarManager
    {
        private readonly IWpfTextView _textView;
        private readonly ITextDocumentFactoryService _docFactory;
        private readonly IAdornmentLayer _layer;

        private Border _promptRoot;
        private TextBox _promptInput;
        private TextBlock _statusLabel;
        private Button _applyButton;
        private Button _cancelButton;
        private CancellationTokenSource _cts;
        private SnapshotSpan _targetSpan;
        private bool _isOpen;
        private bool _isRunning;

        internal InlineEditBarManager(IWpfTextView textView, ITextDocumentFactoryService docFactory)
        {
            _textView = textView;
            _docFactory = docFactory;
            _layer = textView.GetAdornmentLayer("LocalPilotInlineEditBar");

            _textView.VisualElement.PreviewKeyDown += OnEditorPreviewKeyDown;
            _textView.LayoutChanged += OnLayoutChanged;
            _textView.Closed += OnViewClosed;
        }

        private void OnViewClosed(object sender, EventArgs e)
        {
            _textView.VisualElement.PreviewKeyDown -= OnEditorPreviewKeyDown;
            _textView.LayoutChanged -= OnLayoutChanged;
            _textView.Closed -= OnViewClosed;
            CancelRunningTask();
        }

        private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_textView.IsClosed) return;

            bool altPressed = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
            bool ctrlOrShift = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != ModifierKeys.None;

            if (altPressed && !ctrlOrShift && e.Key == Key.System && e.SystemKey == Key.I)
            {
                e.Handled = true;
                if (_isOpen)
                {
                    _promptInput?.Focus();
                }
                else
                {
                    OpenPromptBar();
                }
                return;
            }

            if (_isOpen && e.Key == Key.Escape)
            {
                e.Handled = true;
                ClosePromptBar();
            }
        }

        private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
        {
            if (_isOpen && _promptRoot != null)
            {
                PositionPromptBar();
            }
        }

        private void OpenPromptBar()
        {
            if (_textView.IsClosed || _layer == null) return;

            _targetSpan = ResolveTargetSpan();
            EnsurePromptUi();

            _isOpen = true;
            _isRunning = false;
            _promptInput.Text = string.Empty;
            _promptInput.IsEnabled = true;
            _applyButton.IsEnabled = true;
            _statusLabel.Text = BuildScopeHint(_targetSpan);
            _statusLabel.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));

            _layer.RemoveAllAdornments();
            _layer.AddAdornment(AdornmentPositioningBehavior.ViewportRelative, null, null, _promptRoot, null);
            PositionPromptBar();

            _promptInput.Focus();
            Keyboard.Focus(_promptInput);
        }

        private void ClosePromptBar()
        {
            CancelRunningTask();
            _isOpen = false;
            _isRunning = false;
            _layer?.RemoveAllAdornments();
            if (!_textView.IsClosed)
            {
                _textView.VisualElement.Focus();
            }
        }

        private void CancelRunningTask()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        private void EnsurePromptUi()
        {
            if (_promptRoot != null) return;

            var bg = new SolidColorBrush(Color.FromRgb(24, 24, 30));
            var borderBrush = new SolidColorBrush(Color.FromRgb(99, 102, 241));
            var inputBg = new SolidColorBrush(Color.FromRgb(17, 17, 22));
            var inputBorder = new SolidColorBrush(Color.FromRgb(63, 63, 78));
            var fg = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            var muted = new SolidColorBrush(Color.FromRgb(148, 163, 184));

            var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var title = new TextBlock
            {
                Text = "⚡ LocalPilot Inline Edit",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(165, 180, 252)),
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusLabel = new TextBlock
            {
                Text = string.Empty,
                FontSize = 10.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(10, 0, 0, 0)
            };
            DockPanel.SetDock(title, Dock.Left);
            headerRow.Children.Add(title);
            headerRow.Children.Add(_statusLabel);

            _promptInput = new TextBox
            {
                MinWidth = 360,
                MaxWidth = 460,
                FontSize = 12.5,
                Padding = new Thickness(8, 6, 8, 6),
                Background = inputBg,
                Foreground = fg,
                CaretBrush = fg,
                BorderBrush = inputBorder,
                BorderThickness = new Thickness(1),
                AcceptsReturn = false
            };
            _promptInput.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    TriggerEdit();
                }
                else if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    ClosePromptBar();
                }
            };

            _applyButton = new Button
            {
                Content = "Apply (Enter)",
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Background = new SolidColorBrush(Color.FromRgb(79, 70, 229)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            _applyButton.Click += (s, e) => TriggerEdit();

            _cancelButton = new Button
            {
                Content = "Esc",
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 11,
                Background = new SolidColorBrush(Color.FromRgb(45, 45, 56)),
                Foreground = muted,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            _cancelButton.Click += (s, e) => ClosePromptBar();

            var footerRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 7, 0, 0)
            };
            footerRow.Children.Add(_applyButton);
            footerRow.Children.Add(_cancelButton);

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(headerRow);
            stack.Children.Add(_promptInput);
            stack.Children.Add(footerRow);

            _promptRoot = new Border
            {
                Width = 430,
                Padding = new Thickness(10, 8, 10, 8),
                Background = bg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(7),
                Child = stack,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 14,
                    ShadowDepth = 3,
                    Opacity = 0.45
                }
            };
        }

        private void PositionPromptBar()
        {
            if (_promptRoot == null || _textView.IsClosed) return;

            double barWidth = _promptRoot.Width;
            double barHeight = 96;

            double caretX = _textView.Caret.Left - _textView.ViewportLeft;
            double caretY = _textView.Caret.Bottom - _textView.ViewportTop + 6;

            if (double.IsNaN(caretX) || caretX < 12) caretX = 12;
            if (double.IsNaN(caretY) || caretY < 12) caretY = 12;

            double maxX = Math.Max(12, _textView.ViewportWidth - barWidth - 18);
            double maxY = Math.Max(12, _textView.ViewportHeight - barHeight - 18);

            double x = Math.Min(caretX, maxX);
            double y = caretY > maxY ? Math.Max(12, _textView.Caret.Top - _textView.ViewportTop - barHeight - 6) : caretY;

            Canvas.SetLeft(_promptRoot, x);
            Canvas.SetTop(_promptRoot, y);
        }

        private SnapshotSpan ResolveTargetSpan()
        {
            if (!_textView.Selection.IsEmpty)
            {
                return _textView.Selection.SelectedSpans[0];
            }

            var caretLine = _textView.Caret.Position.BufferPosition.GetContainingLine();
            var snapshot = _textView.TextSnapshot;
            int startLine = Math.Max(0, caretLine.LineNumber - 2);
            int endLine = Math.Min(snapshot.LineCount - 1, caretLine.LineNumber + 2);
            var start = snapshot.GetLineFromLineNumber(startLine).Start;
            var end = snapshot.GetLineFromLineNumber(endLine).End;
            return new SnapshotSpan(start, end);
        }

        private static string BuildScopeHint(SnapshotSpan span)
        {
            var snapshot = span.Snapshot;
            int sLine = snapshot.GetLineNumberFromPosition(span.Start) + 1;
            int eLine = snapshot.GetLineNumberFromPosition(span.End) + 1;
            return sLine == eLine ? $"Line {sLine}" : $"Lines {sLine}-{eLine}";
        }

        private void TriggerEdit()
        {
            if (_isRunning) return;
            string instruction = _promptInput?.Text?.Trim();
            if (string.IsNullOrEmpty(instruction)) return;

            if (_textView.TextBuffer.IsReadOnly(_targetSpan.Span))
            {
                _statusLabel.Text = "Buffer is read-only.";
                _statusLabel.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                return;
            }

            string model = LocalPilotSettings.Instance.ChatModel;
            if (string.IsNullOrWhiteSpace(model))
            {
                _statusLabel.Text = "No chat model selected.";
                _statusLabel.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                return;
            }

            _isRunning = true;
            _promptInput.IsEnabled = false;
            _applyButton.IsEnabled = false;
            _statusLabel.Text = "Generating edit...";
            _statusLabel.Foreground = new SolidColorBrush(Color.FromRgb(129, 140, 248));

            CancelRunningTask();
            var localCts = new CancellationTokenSource();
            _cts = localCts;
            var ct = localCts.Token;

            string filePath = GetFilePath();
            string selectedText = _targetSpan.GetText();
            string fullBefore = _textView.TextSnapshot.GetText();
            int startOffset = _targetSpan.Start.Position;
            int length = _targetSpan.Length;
            ITrackingSpan trackingSpan = _targetSpan.Snapshot.CreateTrackingSpan(_targetSpan.Span, SpanTrackingMode.EdgeInclusive);

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var llm = LlmProviderFactory.GetService();
                    string lang = Path.GetExtension(filePath ?? ".cs").TrimStart('.');
                    if (string.IsNullOrWhiteSpace(lang)) lang = "csharp";

                    var messages = new List<ChatMessage>
                    {
                        new ChatMessage
                        {
                            Role = "system",
                            Content = "You are an expert code editor inside Visual Studio. " +
                                      "Return ONLY the replacement code for the target snippet—no explanations, no markdown prose, " +
                                      "and preserve indentation and surrounding style."
                        },
                        new ChatMessage
                        {
                            Role = "user",
                            Content = $"File: {Path.GetFileName(filePath ?? "Editor.cs")}\n" +
                                      $"Instruction: {instruction}\n\n" +
                                      $"Target snippet ({lang}):\n```{lang}\n{selectedText}\n```"
                        }
                    };

                    string raw = await llm.ChatAsync(model, messages, null, ct).ConfigureAwait(false);
                    string edited = StripCodeFences(raw);
                    if (string.IsNullOrWhiteSpace(edited))
                    {
                        await ShowErrorOnUiAsync("Model returned empty output.");
                        return;
                    }

                    string candidateFull = fullBefore.Substring(0, startOffset) + edited + fullBefore.Substring(startOffset + length);
                    if (string.Equals(Path.GetExtension(filePath), ".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        string syntaxErr = ToolRegistry.ValidateCSharpSyntax(fullBefore, candidateFull);
                        if (!string.IsNullOrEmpty(syntaxErr))
                        {
                            await ShowErrorOnUiAsync($"Syntax check failed: {syntaxErr}");
                            return;
                        }
                    }

                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

                    if (_textView.IsClosed || ct.IsCancellationRequested) return;

                    var currentSnapshot = _textView.TextBuffer.CurrentSnapshot;
                    var trackedSpan = trackingSpan.GetSpan(currentSnapshot);
                    if (!string.Equals(trackedSpan.GetText(), selectedText, StringComparison.Ordinal))
                    {
                        await ShowErrorOnUiAsync("Target code changed while generating edit.");
                        return;
                    }

                    if (_textView.TextBuffer.IsReadOnly(trackedSpan.Span))
                    {
                        await ShowErrorOnUiAsync("Buffer is read-only.");
                        return;
                    }

                    using (var edit = _textView.TextBuffer.CreateEdit())
                    {
                        edit.Replace(trackedSpan.Span, edited);
                        edit.Apply();
                    }

                    string afterFull = _textView.TextBuffer.CurrentSnapshot.GetText();
                    if (!string.IsNullOrEmpty(filePath))
                    {
                        InlineDiffService.Instance.SetFileDiff(filePath, fullBefore, afterFull);
                        _ = Task.Run(() => SymbolIndexService.Instance.GetRoslynProvider()?.SynchronizeDocumentAsync(filePath));
                    }

                    ClosePromptBar();
                }
                catch (OperationCanceledException)
                {
                    // Cancelled by user
                }
                catch (Exception ex)
                {
                    await ShowErrorOnUiAsync(ex.Message);
                }
                finally
                {
                    Interlocked.CompareExchange(ref _cts, null, localCts);
                    try { localCts.Dispose(); } catch { }
                }
            });
        }

        private async Task ShowErrorOnUiAsync(string message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!_isOpen || _textView.IsClosed) return;
            _isRunning = false;
            _promptInput.IsEnabled = true;
            _applyButton.IsEnabled = true;
            _statusLabel.Text = message.Length > 48 ? message.Substring(0, 45) + "..." : message;
            _statusLabel.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            _promptInput.Focus();
        }

        private string GetFilePath()
        {
            if (_docFactory != null &&
                _docFactory.TryGetTextDocument(_textView.TextBuffer, out ITextDocument doc))
            {
                return doc.FilePath;
            }
            return null;
        }

        public static string StripCodeFences(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string trimmed = text.Trim();

            var match = Regex.Match(trimmed, @"```[a-zA-Z0-9_+#.-]*[ \t]*\r?\n([\s\S]*?)\r?\n?[ \t]*```");
            if (match.Success) return match.Groups[1].Value;

            return trimmed;
        }
    }
}
