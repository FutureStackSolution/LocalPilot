using LocalPilot.Models;
using LocalPilot.Services;
using LocalPilot.Settings;
using LocalPilot.Chat.ViewModels;
using System.IO;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Community.VisualStudio.Toolkit;
using System.Linq;

namespace LocalPilot.Chat
{
    public partial class LocalPilotChatControl : UserControl
    {
        private readonly ILlmService _ollama;
        private readonly List<ChatMessage> _history = new List<ChatMessage>();
        private CancellationTokenSource _cts;
        private string _lastAuthoringCode = null; // Buffer for original code during Refactor/Fix
        private string _currentAction = null;     // Tracks active quick action context
        
        // Agent Mode Services
        private readonly ToolRegistry _toolRegistry;
        private readonly AgentOrchestrator _agentOrchestrator;
        private TaskCompletionSource<bool> _permissionTcs;
        private StackPanel _agentCurrentContainer;
        private StackPanel _agentTurnContainer;
        private FrameworkElement _currentTurnStatusHeader;
        private TextBlock _currentTurnTimerText;
        private readonly System.Diagnostics.Stopwatch _taskStopwatch = new System.Diagnostics.Stopwatch();
        private string _lastFormattedElapsed;

        private bool _isStreaming = false;
        private readonly ChatSessionViewModel _sessionViewModel;
        private readonly AgentTurnCoordinator _agentTurnCoordinator;
        private readonly AgentUiRenderer _agentUiRenderer;
        private readonly AgentTurnLayoutBuilder _agentTurnLayoutBuilder;
        private readonly ProjectContextService _projectContext;
        
        // 🚀 NON-BLOCKING QUEUE: Support for "Type-Ahead" messages
        private readonly Queue<string> _requestQueue = new Queue<string>();
        private bool _isProcessingQueue = false;
        
        
        // 🚀 UI Performance State
        private double _lastScrollTime = 0;
        private string _lastRenderedMarkdown = "";
        private object _lastActiveBlockElement = null;
        private string _activeBlockType = null; // "text", "code", "thought"
        private DateTime _lastUiUpdateTime = DateTime.MinValue;
        private StringBuilder _currentChunkSb = new StringBuilder(); // 🚀 Text since last activity
        private StackPanel _currentNarrativeContainer = null;
        private ItemsControl _currentActivityContainer;
        private ScrollViewer _currentActivityScroller;
        private FrameworkElement _currentNarrativeLabel;
        private FrameworkElement _currentActivityLabel;
        private Color _lastThemeColor = Colors.Transparent;
        private CancellationTokenSource _scanCts;
        private long _lastScrollToEndTime = 0;

        // 🚀 STREAMING BUFFER: Batches fragments to prevent thread-marshall flooding
        private readonly StringBuilder _streamingBuffer = new StringBuilder();
        private readonly object _streamingLock = new object();
        private System.Windows.Threading.DispatcherTimer _streamingTimer;

        // Cached Theme Brushes (Updated in UpdateBrushes)
        private Brush _themeWindowBg = Brushes.White;
        private Brush _themeWindowFg = Brushes.Black;
        private Brush _themeSurface  = Brushes.White;
        private Brush _themeBorder   = Brushes.Gray;

        private Brush ThemeWindowBg => _themeWindowBg;
        private Brush ThemeWindowFg => _themeWindowFg;
        private Brush ThemeSurface  => _themeSurface;
        private Brush ThemeBorder   => _themeBorder;

        // Design tokens for rendering logic
        private static readonly FontFamily UIFont      = new FontFamily("Segoe UI");
        private static readonly FontFamily ConsoleFont = new FontFamily("Consolas");
        private readonly ScaleTransform _gridScaleTransform = new ScaleTransform();

        public LocalPilotChatControl()
        {
            InitializeComponent();
            RootGrid.LayoutTransform = _gridScaleTransform;
            _sessionViewModel = new ChatSessionViewModel();
            _agentTurnCoordinator = new AgentTurnCoordinator();
            _agentUiRenderer = new AgentUiRenderer();
            _agentTurnLayoutBuilder = new AgentTurnLayoutBuilder();
            _projectContext = ProjectContextService.Instance;
            DataContext = _sessionViewModel;
            _ollama = LlmProviderFactory.GetService();
            
            // Initialize Agent Services
            _toolRegistry = new ToolRegistry();
            _agentOrchestrator = new AgentOrchestrator(_ollama, _toolRegistry, ProjectContextService.Instance, ProjectMapService.Instance);
            
            // 🚀 SMART FIX INITIALIZATION: Connect the error-watchdog to the brain
            SmartFixService.Instance.Initialize(_agentOrchestrator);
            SmartFixService.Instance.OnFixReady += (suggestion) => {
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () => {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (_isStreaming) return;
                    
                    NotifyBuildError(suggestion.ErrorMessage, suggestion.FilePath, suggestion.Line, 0);
                });
            };
            
            // Wire up Agent events
            _agentOrchestrator.OnStatusUpdate += OnAgentStatusUpdate;
            _agentOrchestrator.OnToolCallPending += OnAgentToolCallPending;
            _agentOrchestrator.OnMessageFragment += OnAgentMessageFragment;
            _agentOrchestrator.OnMessageCompleted += OnAgentMessageCompleted;
            _agentOrchestrator.OnTurnModificationsPending += OnAgentModificationsPending;
            _agentOrchestrator.OnPerformanceWarning += OnAgentPerformanceWarning;
            _agentOrchestrator.RequestPermissionAsync = HandlePermissionRequestAsync;



            UpdateBrushes();
            
            // Initialize history immediately to prevent race conditions during async loading
            if (_history.Count == 0) ShowWelcomeMessage();
            
            // Initialize Streaming Timer (30 FPS)
            _streamingTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background);
            _streamingTimer.Interval = TimeSpan.FromMilliseconds(32);
            _streamingTimer.Tick += OnStreamingTimerTick;
            TxtInput.TextChanged += TxtInput_TextChanged;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private CancellationTokenSource _shadowSearchCts;
        private string _lastShadowResults;

        private string _autocompleteTriggerPrefix = "";
        private int _autocompleteTriggerStart = -1;

        private static readonly System.Text.RegularExpressions.Regex ChipMentionRegex
            = new System.Text.RegularExpressions.Regex(@"@([A-Za-z0-9_.\-\\/]+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        private void TxtInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateAutocompletePopup();
            RefreshContextChips();

            if (_shadowSearchCts != null)
            {
                try { _shadowSearchCts.Cancel(); _shadowSearchCts.Dispose(); } catch { }
            }
            
            _shadowSearchCts = new CancellationTokenSource();
            var ct = _shadowSearchCts.Token;

            string text = TxtInput.Text;
            if (text.Length < 10) return;

            _ = Task.Run(async () =>
            {
                try {
                    await Task.Delay(500, ct); 
                    if (ct.IsCancellationRequested) return;

                    string context = await _projectContext.SearchContextAsync(_ollama, text, topN: 3, ct: ct);
                    if (!string.IsNullOrEmpty(context)) {
                        _lastShadowResults = context;
                    }
                } catch { }
            });
        }

        private string _pendingErrorFile;
        private int _pendingErrorLine;

        public void NotifyBuildError(string message, string file, int line, int column)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                TxtBuildErrorMsg.Text = message;
                _pendingErrorFile = file;
                _pendingErrorLine = line;
                BuildErrorBanner.Visibility = Visibility.Visible;
                DebouncedScrollToEnd();
            });
        }

        private void BtnDismissBuildError_Click(object sender, RoutedEventArgs e)
        {
            BuildErrorBanner.Visibility = Visibility.Collapsed;
        }

        private void BtnFixBuildError_Click(object sender, RoutedEventArgs e)
        {
            string errorMsg = TxtBuildErrorMsg.Text;
            BuildErrorBanner.Visibility = Visibility.Collapsed;
            _ = RunAgentTaskAsync($"/fix Build Error: {errorMsg} in {_pendingErrorFile} at line {_pendingErrorLine}");
        }

        private void BtnRate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Placeholder URL for the Marketplace
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://marketplace.visualstudio.com/items?itemName=FutureStack.LocalPilot") { UseShellExecute = true });
            }
            catch { }
        }

        private void BtnFeedback_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/FutureStackSolution/LocalPilot/issues") { UseShellExecute = true });
            }
            catch { }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            UpdateBrushes();
            
            // Only show welcome if history was cleared or never initialized.
            if (_history.Count == 0) 
            {
                ShowWelcomeMessage();
            }

            VSColorTheme.ThemeChanged += OnThemeChanged;

            _scanCts = new CancellationTokenSource();

            // 🚀 Professional Background Grounding
            if (LocalPilotSettings.Instance.EnableProjectMap)
            {
                _ = StartBackgroundIndexingAsync();
            }

            // 🚀 PERFORMANCE OPTIMIZER: Initial scan of the active document
            _ = Task.Run(async () => {
                try 
                {
                    await Task.Delay(5000, _scanCts.Token); // Wait for warm-up
                    await ScanCurrentFileForPerformanceAsync(_scanCts.Token);
                }
                catch (OperationCanceledException) { }
            });

            AgentOrchestrator.OnLiveTelemetryUpdated -= OnOrchestratorLiveTelemetry;
            AgentOrchestrator.OnLiveTelemetryUpdated += OnOrchestratorLiveTelemetry;
            _ = LoadChatModelsAsync();
            UpdateCapabilityPills();
        }

        private async Task ScanCurrentFileForPerformanceAsync(CancellationToken ct = default)
        {
            if (_isStreaming || ct.IsCancellationRequested) return;

            try
            {
                var activeDoc = await VS.Documents.GetActiveDocumentViewAsync();
                if (ct.IsCancellationRequested || activeDoc?.FilePath == null) return;

                string content = activeDoc.TextBuffer.CurrentSnapshot.GetText();
                var issues = await PerformanceOptimizer.Instance.AnalyzeFileAsync(activeDoc.FilePath, content, ct);

                if (ct.IsCancellationRequested) return;

                if (issues.Any())
                {
                    var primary = issues.First();
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    AppendAIBanner($"Performance Optimizer found a bottleneck in {System.IO.Path.GetFileName(primary.FilePath)}: {primary.Title}.", "Optimize with AI", () => {
                        _ = RunAgentTaskAsync($"Analyze and optimize the {primary.Title} issue at line {primary.Line} in {primary.FilePath}. {primary.Description}");
                    });
                }
            }
            catch { }
        }

        private async Task StartBackgroundIndexingAsync()
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var solution = await VS.Solutions.GetCurrentSolutionAsync();
                if (solution == null || string.IsNullOrEmpty(solution.FullPath)) return;

                string root = System.IO.Path.GetDirectoryName(solution.FullPath);
                LocalPilotLogger.Log($"[Background] Triggering pre-emptive project map warmup for {root}...");

                // Warm up the Project Map only (RAG indexing is already done by LocalPilotPackage on startup)
                _ = Task.Run(async () => {
                    await ProjectMapService.Instance.GenerateProjectMapAsync(root);
                });
            }
            catch (Exception ex)
            {
                LocalPilotLogger.Log($"[Background] Pre-indexing failed: {ex.Message}");
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            VSColorTheme.ThemeChanged -= OnThemeChanged;
            AgentOrchestrator.OnLiveTelemetryUpdated -= OnOrchestratorLiveTelemetry;
            _streamingTimer?.Stop();

            try { _permissionTcs?.TrySetResult(false); } catch { }

            try { _shadowSearchCts?.Cancel(); _shadowSearchCts?.Dispose(); } catch { }
            _shadowSearchCts = null;

            try { _scanCts?.Cancel(); _scanCts?.Dispose(); } catch { }
            _scanCts = null;

            try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
            _cts = null;
        }

        private ScrollViewer _scrollViewer;
        private void DebouncedScrollToEnd()
        {
            long now = DateTime.Now.Ticks / 10000;
            if (now - _lastScrollToEndTime > 40) // ~25 FPS scroll limit to avoid layout thrashing
            {
                if (_scrollViewer == null)
                {
                    _scrollViewer = FindVisualChild<ScrollViewer>(MessagesContainer);
                    if (_scrollViewer != null)
                    {
                        LocalPilotLogger.Log("[UI] Chat ScrollViewer hooked for virtualization.", LogCategory.UI, LogSeverity.Debug);
                    }
                }
                
                _scrollViewer?.ScrollToEnd();
                _lastScrollToEndTime = now;
            }
        }

        private T FindVisualChild<T>(DependencyObject obj) where T : DependencyObject
        {
            if (obj == null) return null;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                var child = VisualTreeHelper.GetChild(obj, i);
                if (child is T t) return t;
                var childOfChild = FindVisualChild<T>(child);
                if (childOfChild != null) return childOfChild;
            }
            return null;
        }

        private void OnThemeChanged(ThemeChangedEventArgs e) => UpdateBrushes();

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, ExactSpelling = true)]
        private static extern short GetKeyState(int keyCode);

        private bool IsCtrlPressed()
        {
            return (Keyboard.Modifiers & ModifierKeys.Control) != 0 ||
                   Keyboard.IsKeyDown(Key.LeftCtrl) ||
                   Keyboard.IsKeyDown(Key.RightCtrl) ||
                   (GetKeyState(0x11) & 0x8000) != 0;
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            bool isCtrl = IsCtrlPressed();

            if (isCtrl)
            {
                e.Handled = true;
                double zoomDelta = e.Delta > 0 ? 0.05 : -0.05;
                double newZoom = Math.Max(0.5, Math.Min(3.0, LocalPilotSettings.Instance.ZoomFactor + zoomDelta));
                
                if (Math.Abs(newZoom - LocalPilotSettings.Instance.ZoomFactor) > 0.01)
                {
                    LocalPilotSettings.Instance.ZoomFactor = newZoom;
                    LocalPilot.Options.SettingsPersistence.Save(LocalPilotSettings.Instance);
                    UpdateBrushes();
                }
            }
            else
            {
                base.OnPreviewMouseWheel(e);
            }
        }

        private void UpdateBrushes()
        {
            try
            {
                // Dynamic Font Scaling Resolution
                double vsFontSize = 11.5;
                if (Application.Current.TryFindResource(VsFonts.CaptionFontSizeKey) is double doubleSize)
                {
                    vsFontSize = doubleSize;
                }
                else if (Application.Current.TryFindResource(VsFonts.CaptionFontSizeKey) is float floatSize)
                {
                    vsFontSize = (double)floatSize;
                }
                
                double vsScale = vsFontSize / 11.5;
                double userZoom = LocalPilotSettings.Instance.ZoomFactor;
                double finalScale = vsScale * userZoom;
                
                // Clamp scale factor to a safe range
                finalScale = Math.Max(0.5, Math.Min(3.0, finalScale));
                
                _gridScaleTransform.ScaleX = finalScale;
                _gridScaleTransform.ScaleY = finalScale;

                // Base theme brushes from Visual Studio
                var toolWindowBg = Application.Current.FindResource(VsBrushes.ToolWindowBackgroundKey) as SolidColorBrush;
                if (toolWindowBg == null) return;
                
                // 🚀 PERFORMANCE GUARD: Skip if the theme color hasn't actually changed
                if (toolWindowBg.Color == _lastThemeColor) return;
                _lastThemeColor = toolWindowBg.Color;

                var toolWindowFg = Application.Current.FindResource(VsBrushes.ToolWindowTextKey) as Brush ?? Brushes.Black;
                var grayText     = Application.Current.FindResource(VsBrushes.GrayTextKey) as Brush ?? Brushes.DarkGray;

                var baseBgColor = toolWindowBg.Color;
                bool isDark = IsDark(baseBgColor);

                // Derived surfaces for better separation across Dark/Light/Blue themes
                var menuBgColor = AdjustColor(baseBgColor, isDark ? 8 : -8);
                var userBubbleColor = AdjustColor(baseBgColor, isDark ? 12 : -12);

                this.Resources["LpWindowBgBrush"] = CreateFrozenBrush(baseBgColor);
                this.Resources["LpWindowFgBrush"] = toolWindowFg;
                this.Resources["LpMenuBgBrush"] = (Brush)Application.Current.FindResource(VsBrushes.ToolWindowBackgroundKey);
                this.Resources["LpMenuBorderBrush"] = (Brush)Application.Current.FindResource(VsBrushes.ToolWindowBorderKey);
                this.Resources["LpMutedFgBrush"] = grayText;
                if (!isDark)
                    this.Resources["LpMutedFgBrush"] = CreateFrozenBrush(Color.FromRgb(0x40, 0x40, 0x40));

                // Solid surfaces only (no alpha) — avoids layered transparency bugs in VS-hosted WPF
                this.Resources["LpCodeHeaderBgBrush"] = CreateFrozenBrush(AdjustColor(menuBgColor, isDark ? -10 : 10));
                this.Resources["LpCodeContentBgBrush"] = CreateFrozenBrush(AdjustColor(baseBgColor, isDark ? -4 : 4));
                this.Resources["LpBannerBgBrush"] = CreateFrozenBrush(AdjustColor(menuBgColor, isDark ? -6 : 6));

                // 🎨 Accent & Highlight area - Aggressive Discovery with Vibrance Guard
                var accentBrush = Application.Current.FindResource(VsBrushes.HighlightKey) as Brush
                                  ?? Application.Current.FindResource(VsBrushes.ControlLinkTextKey) as Brush
                                  ?? CreateFrozenBrush(Color.FromRgb(0x2D, 0x8C, 0xFF));
                
                var accentColor = (accentBrush as SolidColorBrush)?.Color ?? Color.FromRgb(0x2D, 0x8C, 0xFF);

                // 🛡️ ACCENT VIBRANCE & CONTRAST GUARD
                if (!isDark && (accentColor.R > 200 && accentColor.G > 200 && accentColor.B > 200))
                {
                    accentColor = Color.FromRgb(0x00, 0x5A, 0x9E); // Deep Professional Blue
                    accentBrush = CreateFrozenBrush(accentColor);
                }

                this.Resources["LpAccentBrush"]    = accentBrush;
                this.Resources["LpAccentHoverBrush"] = CreateFrozenBrush(AdjustColor(accentColor, isDark ? 28 : -28));

                this.Resources["LpSelectionBrush"] = this.TryFindResource(VsBrushes.HighlightKey) as Brush ?? accentBrush;
                
                // 🛡️ TRULY THEME-AWARE CONTRAST ENGINE
                bool isBgLight = (baseBgColor.R + baseBgColor.G + baseBgColor.B) / 3.0 > 128;
                bool isAccentLight = (accentColor.R + accentColor.G + accentColor.B) / 3.0 > 180;
                
                if (isBgLight && isAccentLight)
                {
                    accentColor = Color.FromRgb(0x00, 0x5A, 0x9E); // Corporate Blue
                    this.Resources["LpAccentBrush"] = CreateFrozenBrush(accentColor);
                }

                // Standard high-contrast brushes
                this.Resources["LpSendIconBrush"]  = (isBgLight && isAccentLight) ? Brushes.Black : Brushes.White;
                this.Resources["LpKeywordFgBrush"] = isBgLight ? CreateFrozenBrush(Color.FromRgb(0x00, 0x4B, 0x8F)) : CreateFrozenBrush(Color.FromRgb(0x4F, 0xAA, 0xFF));
                this.Resources["LpStopBrush"]       = CreateFrozenBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)); // Action Red

                this.Resources["LpHoverBgBrush"] = CreateFrozenBrush(AdjustColor(menuBgColor, isBgLight ? -14 : 14));
                this.Resources["LpUserBubbleBgBrush"] = CreateFrozenBrush(userBubbleColor);
                this.Resources["LpSuccessBrush"]    = CreateFrozenBrush(Color.FromRgb(0x4E, 0xC9, 0xB0));

                // 🚀 ERROR BANNER THEMING: Dynamic safety colors
                if (isDark)
                {
                    this.Resources["LpErrorBgBrush"] = CreateFrozenBrush(Color.FromRgb(0x45, 0x1A, 0x1A)); // Deep Crimson
                    this.Resources["LpErrorFgBrush"] = Brushes.White;
                    this.Resources["LpErrorSubFgBrush"] = CreateFrozenBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
                    this.Resources["LpErrorBorderBrush"] = CreateFrozenBrush(Color.FromRgb(0xFF, 0x44, 0x44));
                }
                else
                {
                    this.Resources["LpErrorBgBrush"] = CreateFrozenBrush(Color.FromRgb(0xFF, 0xF2, 0xF2)); // Soft Pink
                    this.Resources["LpErrorFgBrush"] = CreateFrozenBrush(Color.FromRgb(0x33, 0x33, 0x33)); // Dark Text
                    this.Resources["LpErrorSubFgBrush"] = CreateFrozenBrush(Color.FromRgb(0x66, 0x66, 0x66));
                    this.Resources["LpErrorBorderBrush"] = CreateFrozenBrush(Color.FromRgb(0xCC, 0x00, 0x00));
                }

                // 🚀 CACHE SYNC: Update the backing fields for fast access
                _themeWindowBg = (Brush)this.Resources["LpWindowBgBrush"];
                _themeWindowFg = (Brush)this.Resources["LpWindowFgBrush"];
                _themeSurface  = (Brush)this.Resources["LpMenuBgBrush"];
                _themeBorder   = (Brush)this.Resources["LpMenuBorderBrush"];

                UpdateSyntaxBrushes();
                MessagesContainer.Background = _themeWindowBg;
                
            }
            catch { }
        }

        private void UpdateSyntaxBrushes()
        {
            var bgBrush = Application.Current.FindResource(VsBrushes.ToolWindowBackgroundKey) as SolidColorBrush;
            bool isDark = bgBrush != null && (bgBrush.Color.R + bgBrush.Color.G + bgBrush.Color.B) / 3.0 < 128;

            if (isDark)
            {
                SetBrush("LpCodeKwBrush",      Color.FromRgb(0x56, 0x9C, 0xD6)); 
                SetBrush("LpCodeCommentBrush", Color.FromRgb(0x6A, 0x99, 0x55)); 
                SetBrush("LpCodeStringBrush",  Color.FromRgb(0xD6, 0x9D, 0x85)); 
                SetBrush("LpCodeNumberBrush",  Color.FromRgb(0xB5, 0xCE, 0xA8)); 
                SetBrush("LpCodeTypeBrush",    Color.FromRgb(0x4E, 0xC9, 0xB0)); 
                SetBrush("LpCodeMethodBrush",  Color.FromRgb(0xDC, 0xDC, 0xAA)); 
            }
            else
            {
                SetBrush("LpCodeKwBrush",      Color.FromRgb(0x00, 0x00, 0xFF)); 
                SetBrush("LpCodeCommentBrush", Color.FromRgb(0x00, 0x80, 0x00)); 
                SetBrush("LpCodeStringBrush",  Color.FromRgb(0xA3, 0x15, 0x15)); 
                SetBrush("LpCodeNumberBrush",  Color.FromRgb(0x09, 0x86, 0x58)); 
                SetBrush("LpCodeTypeBrush",    Color.FromRgb(0x26, 0x7F, 0x99)); 
                SetBrush("LpCodeMethodBrush",  Color.FromRgb(0x79, 0x5E, 0x26)); 
            }
        }

        private void SetBrush(string key, Color color)
        {
            if (this.Resources[key] is SolidColorBrush existing && existing.Color == color) return;
            this.Resources[key] = CreateFrozenBrush(color);
        }

        private SolidColorBrush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static bool IsDark(Color c)
        {
            return ((c.R + c.G + c.B) / 3.0) < 128;
        }

        private static Color AdjustColor(Color c, int delta)
        {
            byte Clamp(int v) => (byte)Math.Max(0, Math.Min(255, v));
            return Color.FromArgb(
                c.A,
                Clamp(c.R + delta),
                Clamp(c.G + delta),
                Clamp(c.B + delta));
        }

        private void SetResourceBrush(string key, object vsKey, Brush fallback)
        {
            var brush = Application.Current.FindResource(vsKey) as Brush;
            if (brush != null)
            {
                if (brush.CanFreeze) brush.Freeze(); 
                this.Resources[key] = brush;
            }
            else if (fallback != null)
            {
                this.Resources[key] = fallback;
            }
        }

        // ── Welcome message ───────────────────────────────────────────────────
        private void ShowWelcomeMessage()
        {
            _history.Clear();
            _history.Add(new ChatMessage
            {
                Role    = "system",
                Content = PromptLoader.GetPrompt("SystemPrompt")
            });

            MessagesContainer.Items.Clear();
            if (WelcomePanel != null)
                WelcomePanel.Visibility = Visibility.Visible;
        }

        // ── Send message ──────────────────────────────────────────────────────

        private void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            if (_isStreaming)
            {
                LocalPilotLogger.Log("[Chat] Manual stop requested. Cancelling stream and clearing queue.");
                _cts?.Cancel();
                _requestQueue.Clear();
                SetStreaming(false);
            }
            else
            {
                HandleSendInput();
            }
        }

        private void UpdateAutocompletePopup()
        {
            try
            {
                string text = TxtInput.Text ?? "";
                int caret = Math.Max(0, Math.Min(TxtInput.CaretIndex, text.Length));
                string beforeCaret = text.Substring(0, caret);

                // 1. Slash command at start of input (before any space)
                if (beforeCaret.StartsWith("/") && !beforeCaret.Contains(" ") && !beforeCaret.Contains("\n"))
                {
                    var slashItems = ChatMentionService.GetSlashSuggestions(beforeCaret);
                    if (slashItems.Count > 0)
                    {
                        _autocompleteTriggerStart = 0;
                        _autocompleteTriggerPrefix = beforeCaret;
                        LstAutocomplete.ItemsSource = slashItems;
                        LstAutocomplete.SelectedIndex = 0;
                        AutocompletePopup.IsOpen = true;
                        return;
                    }
                }

                // 2. '@' mention token immediately before caret
                int atIdx = beforeCaret.LastIndexOf('@');
                if (atIdx >= 0 && (atIdx == 0 || char.IsWhiteSpace(beforeCaret[atIdx - 1])))
                {
                    string token = beforeCaret.Substring(atIdx + 1);
                    if (!token.Contains(" ") && !token.Contains("\n"))
                    {
                        string solRoot = _toolRegistry?.WorkspaceRoot;
                        var mentionItems = ChatMentionService.GetMentionSuggestions(token, solRoot);
                        if (mentionItems.Count > 0)
                        {
                            _autocompleteTriggerStart = atIdx;
                            _autocompleteTriggerPrefix = "@" + token;
                            LstAutocomplete.ItemsSource = mentionItems;
                            LstAutocomplete.SelectedIndex = 0;
                            AutocompletePopup.IsOpen = true;
                            return;
                        }
                    }
                }

                AutocompletePopup.IsOpen = false;
            }
            catch
            {
                AutocompletePopup.IsOpen = false;
            }
        }

        private void RefreshContextChips()
        {
            if (ContextChipsPanel == null) return;
            ContextChipsPanel.Children.Clear();

            string text = TxtInput.Text ?? "";
            var matches = ChipMentionRegex.Matches(text);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                string mention = m.Value;
                if (!seen.Add(mention)) continue;

                var chip = new Border
                {
                    Background = (Brush)this.Resources["LpBannerBgBrush"],
                    BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(7, 2, 5, 2),
                    Margin = new Thickness(0, 0, 6, 4)
                };

                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock
                {
                    Text = mention,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)this.Resources["LpAccentBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                });

                var removeBtn = new Button
                {
                    Content = "×",
                    FontSize = 11,
                    Padding = new Thickness(4, 0, 2, 0),
                    Margin = new Thickness(2, 0, 0, 0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                    Cursor = System.Windows.Input.Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center
                };
                string captured = mention;
                removeBtn.Click += (s, ev) =>
                {
                    string cur = TxtInput.Text ?? "";
                    TxtInput.Text = System.Text.RegularExpressions.Regex.Replace(
                        cur, System.Text.RegularExpressions.Regex.Escape(captured) + @"\s*", "").TrimStart();
                    TxtInput.CaretIndex = TxtInput.Text.Length;
                    TxtInput.Focus();
                };
                sp.Children.Add(removeBtn);

                chip.Child = sp;
                ContextChipsPanel.Children.Add(chip);
            }

            ContextChipsPanel.Visibility = ContextChipsPanel.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void UpdateCapabilityPills()
        {
            if (CapabilityPill == null || TxtCapabilityPill == null) return;
            string root = _toolRegistry?.WorkspaceRoot;
            bool hasMcp = McpHostService.HasConfiguredMcp(root);
            bool hasGraph = ExternalGraphService.Instance.HasGraph ||
                            (!string.IsNullOrEmpty(root) && System.IO.File.Exists(System.IO.Path.Combine(root, "graphify-out", "graph.json")));

            if (hasMcp && hasGraph)
            {
                TxtCapabilityPill.Text = "MCP · Graph";
                CapabilityPill.Visibility = Visibility.Visible;
            }
            else if (hasMcp)
            {
                TxtCapabilityPill.Text = "MCP";
                CapabilityPill.Visibility = Visibility.Visible;
            }
            else if (hasGraph)
            {
                TxtCapabilityPill.Text = "Graph";
                CapabilityPill.Visibility = Visibility.Visible;
            }
            else
            {
                CapabilityPill.Visibility = Visibility.Collapsed;
            }
        }

        private void ApplySelectedAutocomplete()
        {
            if (!(LstAutocomplete.SelectedItem is ChatAutocompleteItem item)) return;
            string text = TxtInput.Text ?? "";
            int start = Math.Max(0, Math.Min(_autocompleteTriggerStart, text.Length));
            int len = Math.Min(_autocompleteTriggerPrefix.Length, text.Length - start);

            string updated = text.Remove(start, len).Insert(start, item.InsertText);
            TxtInput.Text = updated;
            TxtInput.CaretIndex = start + item.InsertText.Length;
            AutocompletePopup.IsOpen = false;
            TxtInput.Focus();
        }

        private void LstAutocomplete_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            ApplySelectedAutocomplete();
        }

        private void TxtInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (AutocompletePopup != null && AutocompletePopup.IsOpen)
            {
                if (e.Key == Key.Down)
                {
                    if (LstAutocomplete.Items.Count > 0)
                        LstAutocomplete.SelectedIndex = (LstAutocomplete.SelectedIndex + 1) % LstAutocomplete.Items.Count;
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Up)
                {
                    if (LstAutocomplete.Items.Count > 0)
                        LstAutocomplete.SelectedIndex = (LstAutocomplete.SelectedIndex - 1 + LstAutocomplete.Items.Count) % LstAutocomplete.Items.Count;
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Escape)
                {
                    AutocompletePopup.IsOpen = false;
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Tab || (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None))
                {
                    ApplySelectedAutocomplete();
                    e.Handled = true;
                    return;
                }
            }

            if (e.Key == Key.Return)
            {
                if (Keyboard.Modifiers == ModifierKeys.Shift)
                {
                    // Shift+Enter: Let it fall through to insert newline
                    return;
                }
                
                // Enter only: Send
                e.Handled = true;
                HandleSendInput();
            }
        }

        private void HandleSendInput()
        {
            string text = TxtInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(text)) return;

            if (_isStreaming)
            {
                // 🚀 QUEUE LOGIC: Add to queue and show visual feedback
                _requestQueue.Enqueue(text);
                AppendUserBubble(text);
                TxtInput.Clear();
                LocalPilotLogger.Log($"[Chat] Message queued: {text.Substring(0, Math.Min(text.Length, 20))}...");
                return;
            }

            TxtInput.Clear();
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await SendMessageAsync(text);
            });
        }

        private async Task SendMessageAsync(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            await RunAgentTaskAsync(text);
        }

        private async Task RunAgentTaskAsync(string task, string modelOverride = null)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ReviewPanel.Visibility = Visibility.Collapsed;

                if (WelcomePanel.Visibility == Visibility.Visible)
                    WelcomePanel.Visibility = Visibility.Collapsed;

                // 🛡️ UI SANITIZATION: Don't show the raw technical XML block if it's a prompt template
                bool isTechnicalPrompt = task.Trim().StartsWith("<task_type>");

                // Ensure bubble is added if it hasn't been added by queue logic already
                if ((_requestQueue.Count == 0 || !_isProcessingQueue) && !isTechnicalPrompt)
                {
                    AppendUserBubble(task);
                }

                // 🛡️ VALIDATION: Ensure model is selected and Ollama is reachable
                var settings = LocalPilotSettings.Instance;
                string modelToUse = modelOverride ?? settings.ChatModel;

                if (string.IsNullOrWhiteSpace(modelToUse) || modelToUse.TrimStart().StartsWith("("))
                {
                    string actionName = modelOverride != null ? "This action" : "Chat";
                    AppendAIBubble($"⚠️ **No Model Selected.**\n\n{actionName} requires a running model. Ensure your local LLM server is running and pick a valid model from the dropdown (or **Tools → Options → LocalPilot**).");
                    return;
                }

                // Quick connectivity check if this is the first message
                if (_history.Count <= 1)
                {
                    bool isOllamaRunning = await _ollama.IsAvailableAsync();
                    if (!isOllamaRunning)
                    {
                        AppendAIBubble($"❌ **Cannot reach Ollama.**\n\nEnsure Ollama is running at `{settings.OllamaBaseUrl}`. You can download it from [ollama.com](https://ollama.com).");
                        return;
                    }
                }

                // 🚀 STATE RESET: Ensure no stale modifications from previous turns leak into this one
                _lastStagedChanges = null;
                _lastTurnCheckpointId = null;
                PerformanceTracer.Instance.StartNewTask();
                SetStreaming(true, modelOverride);
                StartNewAgentTurn();

                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                
                // Use shadow results if available to skip the real-time search latency
                string groundingContext = _lastShadowResults;
                _lastShadowResults = null; 

                await _agentOrchestrator.RunTaskAsync(task, _history, _cts.Token, modelOverride, groundingContext);
            }
            catch (OperationCanceledException)
            {
                 LocalPilotLogger.Log("[Chat] Agent task cancelled.");
            }
            catch (Exception ex)
            {
                AppendAIBubble($"❌ Agent Error: {ex.Message}");
            }
            finally
            {
                // 🚀 AUTO-PROCESS QUEUE
                if (_requestQueue.Count > 0)
                {
                    _isProcessingQueue = true;
                    var nextTask = _requestQueue.Dequeue();
                    _ = RunAgentTaskAsync(nextTask);
                }
                else
                {
                    _isProcessingQueue = false;
                    SetStreaming(false);
                }
            }
        }

        private void StartNewAgentTurn()
        {
            if (WelcomePanel != null && WelcomePanel.Visibility == Visibility.Visible)
                WelcomePanel.Visibility = Visibility.Collapsed;

            _currentChunkSb.Clear();
            _currentNarrativeContainer = null;
            
            // 🚀 PERFORMANCE FEEDBACK: Initialize with a 'Thinking' status immediately
            string initialStatus = _currentAction != null ? 
                _agentTurnCoordinator.BuildStatusState(LocalPilotSettings.Instance.ChatModel, AgentStatus.Thinking, string.Empty, _currentAction).HeaderText :
                "Thinking...";

            var layout = _agentTurnLayoutBuilder.BuildTurnLayout(() => CreateAIHeader(out _currentTurnStatusHeader, initialStatus), this.Resources);
            _agentTurnContainer = layout.TurnContainer;
            _agentCurrentContainer = layout.CurrentContainer;
            _currentActivityContainer = layout.ActivityContainer;
            _currentActivityScroller = layout.ActivityScroller;
            _currentNarrativeContainer = layout.NarrativeContainer;
            _currentNarrativeLabel = layout.NarrativeLabel;
            _currentActivityLabel = layout.ActivityLabel;

            MessagesContainer.Items.Add(new ListBoxItem { Content = _agentTurnContainer, IsHitTestVisible = true });
            
            // Ensure status bar reflects the new turn
            AgentStatusBar.Visibility = Visibility.Visible;
            
            DebouncedScrollToEnd();
        }

        private void OnAgentToolCallPending(ToolCallRequest request)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var display = _agentUiRenderer.GetToolCallDisplayInfo(request);

                // 🚀 UI OPTIMIZATION: We no longer reset narrative blocks during tool calls.
                // This prevents duplication when the turn completes and ensures text remains
                // in a single consistent flow.

                // Append the activity row to the DEDICATED activity container
                AddWorkRow(display.Label, display.Icon, display.Detail);
            });
        }

        private void AddWorkRow(string label, string icon, string detail = null, Brush iconBrush = null)
        {
            if (_agentTurnContainer == null) StartNewAgentTurn();
            if (_currentActivityContainer == null) return;

            var node = _agentUiRenderer.CreateWorkRow(label, icon, detail, this.Resources, iconBrush);
            _currentActivityContainer.Items.Add(node);

            // Update ACTIVITY label visibility and counter
            if (_currentActivityLabel is TextBlock tb)
            {
                int count = _currentActivityContainer.Items.Count;
                tb.Text = $"ACTIVITY ({count})";
                if (tb.Visibility != Visibility.Visible) tb.Visibility = Visibility.Visible;
            }

            if (_currentActivityScroller != null)
            {
                if (_currentActivityScroller.Visibility != Visibility.Visible) _currentActivityScroller.Visibility = Visibility.Visible;
                _currentActivityScroller.ScrollToEnd(); // Fine for inner scroller, but we debounce main
            }
            DebouncedScrollToEnd();
        }


        private void EnsureAgentBubble()
        {
            _agentCurrentContainer = _agentTurnLayoutBuilder.EnsureAgentBubble(
                _agentCurrentContainer,
                () => AppendAIBubble(string.Empty));
        }

        private void OnAgentMessageFragment(string fragment)
        {
            // 🚀 ULTRA-LIGHT DISPATCH: Just push to buffer. No thread marshalling here.
            lock (_streamingLock)
            {
                _streamingBuffer.Append(fragment);
            }
        }

        private void OnStreamingTimerTick(object sender, EventArgs e)
        {
            if (_taskStopwatch.IsRunning)
            {
                string formatted = AgentUiRenderer.FormatDuration(_taskStopwatch.ElapsedMilliseconds);
                if (formatted != _lastFormattedElapsed)
                {
                    _lastFormattedElapsed = formatted;
                    if (_currentTurnTimerText != null)
                    {
                        _currentTurnTimerText.Text = "  " + formatted;
                    }
                    if (TxtAgentTimer != null)
                    {
                        TxtAgentTimer.Text = "·  " + formatted;
                    }
                }
            }

            if (!_isStreaming && _streamingBuffer.Length == 0) return;

            string newText = null;
            lock (_streamingLock)
            {
                if (_streamingBuffer.Length == 0) return;
                newText = _streamingBuffer.ToString();
                _streamingBuffer.Clear();
            }

            if (newText != null)
            {
                _currentChunkSb.Append(newText);

                // Show the RESPONSE header once we actually have text from the model
                if (_currentNarrativeLabel != null && _currentNarrativeLabel.Visibility != Visibility.Visible)
                {
                    _currentNarrativeLabel.Visibility = Visibility.Visible;
                }

                if (_currentNarrativeContainer == null)
                {
                    AppendNarrativeBlock();
                }

                if (_currentNarrativeContainer != null)
                {
                    RenderMarkdownIncremental(_currentNarrativeContainer, _currentChunkSb.ToString());
                }
            }
        }

        private Dictionary<string, (string original, string improved)> _lastStagedChanges;
        private string _lastTurnCheckpointId;

        private void OnAgentModificationsPending(Dictionary<string, (string original, string improved)> stagedChanges)
        {
            if (stagedChanges == null || stagedChanges.Count == 0) return;
            _lastStagedChanges = new Dictionary<string, (string original, string improved)>(stagedChanges, StringComparer.OrdinalIgnoreCase);
            _lastTurnCheckpointId = TurnCheckpointService.Instance.SaveCheckpoint(_lastStagedChanges);

            foreach (var kvp in _lastStagedChanges)
            {
                InlineDiffService.Instance.SetFileDiff(kvp.Key, kvp.Value.original, kvp.Value.improved);
            }

            var firstChange = _lastStagedChanges.FirstOrDefault();
            if (!string.IsNullOrEmpty(firstChange.Key))
            {
                string workspaceRoot = _toolRegistry?.WorkspaceRoot;
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    var prediction = await NextEditPredictor.Instance.PredictNextJumpAsync(
                        firstChange.Key, firstChange.Value.original, firstChange.Value.improved,
                        CancellationToken.None, workspaceRoot);
                    if (prediction != null && !string.IsNullOrEmpty(prediction.TargetFilePath))
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        string fileName = System.IO.Path.GetFileName(prediction.TargetFilePath);
                        AppendAIBanner(
                            $"{fileName}:{prediction.TargetLine} — {prediction.Reason}",
                            $"Jump to {fileName}",
                            () =>
                            {
                                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                                {
                                    var docView = await VS.Documents.OpenAsync(prediction.TargetFilePath);
                                    if (docView?.TextView != null && prediction.TargetLine > 0)
                                    {
                                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                                        var snap = docView.TextView.TextSnapshot;
                                        int zeroLine = Math.Min(Math.Max(0, prediction.TargetLine - 1), Math.Max(0, snap.LineCount - 1));
                                        var line = snap.GetLineFromLineNumber(zeroLine);
                                        docView.TextView.Caret.MoveTo(line.Start);
                                        docView.TextView.ViewScroller.EnsureSpanVisible(new Microsoft.VisualStudio.Text.SnapshotSpan(line.Start, line.End));
                                    }
                                });
                            },
                            "PREDICT NEXT JUMP");
                    }
                });
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                var items = new List<object>();
                foreach (var kvp in stagedChanges)
                {
                    string path = kvp.Key;
                    string original = kvp.Value.original ?? "";
                    string improved = kvp.Value.improved ?? "";

                    int added = 0;
                    int removed = 0;

                    // Simple line-based diff for the badge
                    try {
                        var oldLines = original.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                        var newLines = improved.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                        
                        // Rough heuristic: if one is longer, we count it as additions. 
                        // For a better UI, we'd need a real diffing engine, but this matches the 'plus/minus' look simply.
                        if (newLines.Length > oldLines.Length) added = newLines.Length - oldLines.Length;
                        else if (oldLines.Length > newLines.Length) removed = oldLines.Length - newLines.Length;
                        
                        // Ensure we always show at least +1 or -1 if the content changed at all
                        if (added == 0 && removed == 0 && original != improved) added = 1; 
                    } catch {}

                    items.Add(new { 
                        FullPath = path, 
                        DisplayPath = System.IO.Path.GetFileName(path),
                        AddedCount = $"+{added}",
                        RemovedCount = $"-{removed}"
                    });
                }

                ItemsReviewFiles.ItemsSource = items;
                TxtReviewSummary.Text = $"{stagedChanges.Count} {(stagedChanges.Count == 1 ? "File" : "Files")} With Changes";
                ReviewPanel.Visibility = Visibility.Visible;
                DebouncedScrollToEnd();
            });
        }

        private void BtnAcceptAll_Click(object sender, RoutedEventArgs e)
        {
            ReviewPanel.Visibility = Visibility.Collapsed;
            _lastStagedChanges = null;
            InlineDiffService.Instance.ClearAll();
            AppendAIBubble("Changes accepted.");
        }

        private void BtnRejectAll_Click(object sender, RoutedEventArgs e)
        {
            if (_lastStagedChanges == null && string.IsNullOrEmpty(_lastTurnCheckpointId)) return;
            ReviewPanel.Visibility = Visibility.Collapsed;

            string checkpointId = _lastTurnCheckpointId;
            _lastTurnCheckpointId = null;
            var fallbackChanges = _lastStagedChanges;
            _lastStagedChanges = null;

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!string.IsNullOrEmpty(checkpointId) && TurnCheckpointService.Instance.HasCheckpoint(checkpointId))
                {
                    await TurnCheckpointService.Instance.RevertCheckpointAsync(checkpointId);
                }
                else if (fallbackChanges != null)
                {
                    foreach (var kvp in fallbackChanges)
                    {
                        try
                        {
                            string path = kvp.Key;
                            string original = kvp.Value.original;
                            if (original == null)
                            {
                                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                                continue;
                            }
                            var docView = await VS.Documents.GetDocumentViewAsync(path);
                            if (docView?.TextBuffer != null)
                            {
                                using (var edit = docView.TextBuffer.CreateEdit())
                                {
                                    edit.Replace(0, docView.TextBuffer.CurrentSnapshot.Length, original);
                                    edit.Apply();
                                }
                            }
                            else
                            {
                                System.IO.File.WriteAllText(path, original);
                            }
                        }
                        catch (Exception ex)
                        {
                            LocalPilotLogger.LogError($"[Review] Failed to revert {kvp.Key}", ex);
                        }
                    }
                    InlineDiffService.Instance.ClearAll();
                }

                AppendAIBubble("Changes reverted.");
            });
        }


        private void BtnReview_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var path = btn?.Tag?.ToString();
            if (string.IsNullOrEmpty(path)) return;

            if (_lastStagedChanges != null && _lastStagedChanges.TryGetValue(path, out var contents))
            {
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        // 2. Open Diff view using the internal helper (which handles temp files)
                        string currentContent = File.Exists(path) ? File.ReadAllText(path) : "";
                        await OpenDiffViewAsync(contents.original ?? "", currentContent);
                    }
                    catch (Exception ex)
                    {
                        LocalPilotLogger.LogError($"[Review] Failed to open diff for {path}", ex);
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        AppendAIBubble($"Error: Could not open diff for {Path.GetFileName(path)}.");
                    }
                });
            }
        }


        private void OnAgentMessageCompleted(string fullMessage)
        {
            lock (_streamingLock)
            {
                _streamingBuffer.Clear(); // 🛡️ STOP RACE CONDITION: Discard remaining fragments as we now have the full message.
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                // Final full render to ensure all closing tags/backticks/headings are cleanly formatted.
                if (_currentNarrativeContainer != null)
                {
                    RenderFullMarkdown(_currentNarrativeContainer, fullMessage);
                }
                else
                {
                    // If no current narrative block, try to use the default one for the turn
                    if (_agentTurnContainer != null)
                    {
                        // The primary narrative container is the last StackPanel in the turn layout
                        var narrative = _agentTurnContainer.Children.OfType<StackPanel>().LastOrDefault();
                        if (narrative != null)
                        {
                            RenderFullMarkdown(narrative, fullMessage);
                        }
                        else
                        {
                            // Fallback: Create a new one if turn is empty
                            var newNarrative = AppendNarrativeBlock();
                            if (newNarrative != null) RenderFullMarkdown(newNarrative, fullMessage);
                        }
                    }
                }
                
                _lastUiUpdateTime = DateTime.Now;
                _lastRenderedMarkdown = ""; // Reset for next potential turn

                // Reset narrative state for potential next turn in the same task
                _currentNarrativeContainer = null;
                _currentChunkSb.Clear();
                
                DebouncedScrollToEnd();
            });
        }


        private FrameworkElement BuildThoughtCard(string thought)
        {
            var root = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };

            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4), Opacity = 0.6 };
            header.Children.Add(new TextBlock
            {
                Text = "\uE9CE", // Brain/Intelligence icon
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 9,
                Foreground = (Brush)this.Resources["LpAccentBrush"],
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(new TextBlock
            {
                Text = "THINKING",
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            root.Children.Add(header);

            var rtb = CreateRichTextBox();
            rtb.FontSize = 11;
            rtb.Foreground = (Brush)this.Resources["LpMutedFgBrush"];
            
            // Use existing markdown logic for the thought content
            RenderMarkdown(rtb, thought.Trim());
            
            var border = new Border
            {
                BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(10, 0, 0, 0),
                Margin = new Thickness(4, 0, 0, 2),
                Child = rtb
            };
            
            root.Children.Add(border);
            root.Tag = rtb; // Store reference for incremental updates
            return root;
        }


        private void OnAgentPerformanceWarning(string warning)
        {
            if (string.IsNullOrWhiteSpace(warning)) return;
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                TxtPerfWarningMsg.Text = warning;
                PerformanceWarningBanner.Visibility = Visibility.Visible;
            });
        }

        private void BtnDismissPerfWarning_Click(object sender, RoutedEventArgs e)
        {
            PerformanceWarningBanner.Visibility = Visibility.Collapsed;
        }

        private DateTime _lastStatusDispatchUtc = DateTime.MinValue;

        private void OnAgentStatusUpdate(AgentStatus status, string detail)
        {
            if (status == AgentStatus.Thinking && (DateTime.UtcNow - _lastStatusDispatchUtc).TotalMilliseconds < 150)
            {
                return;
            }
            _lastStatusDispatchUtc = DateTime.UtcNow;

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                string model = LocalPilotSettings.Instance.ChatModel;
                var statusState = _agentTurnCoordinator.BuildStatusState(model, status, detail, _currentAction);
                _sessionViewModel.AgentTurn.StatusText = statusState.HeaderText;
                _sessionViewModel.AgentTurn.DetailText = statusState.DetailText;
                
                if (!statusState.IsCompletion)
                {
                    if (statusState.IsCancelled || statusState.IsFailure)
                    {
                        var container = _agentTurnContainer;
                        _agentCurrentContainer = null;
                        _lastStagedChanges = null;
                _lastTurnCheckpointId = null;
                InlineDiffService.Instance.ClearAll(); // 🛡️ Prevent stale changes from appearing in UI

                        if (_taskStopwatch.ElapsedMilliseconds > 0)
                        {
                            statusState.LatencyMs = _taskStopwatch.ElapsedMilliseconds;
                        }
                        int cancelledTokens = PerformanceTracer.Instance.GetCurrentTaskTokens();
                        if (cancelledTokens > 0)
                        {
                            statusState.TokenCount = cancelledTokens;
                        }

                        if (container != null)
                        {
                            var badge = _agentUiRenderer.CreateTerminalBadge(statusState, this.Resources, out _, out _);
                            container.Children.Add(badge);
                        }
                        else
                        {
                            // Fallback to bubble if turn container is not present
                            AppendAIBubble(statusState.HeaderText);
                        }

                        await Task.Delay(400); // Brief pause for visual confirmation
                        SetStreaming(false);
                    }
                    else
                    {
                        EnsureAgentBubble();
                        AgentStatusBar.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    // 🏁 Task Completed Successfully - Clean exit
                    if (_taskStopwatch.ElapsedMilliseconds > 0)
                    {
                        statusState.LatencyMs = _taskStopwatch.ElapsedMilliseconds;
                    }
                    int taskTokens = PerformanceTracer.Instance.GetCurrentTaskTokens();
                    if (taskTokens > 0)
                    {
                        statusState.TokenCount = taskTokens;
                    }

                    if (_agentTurnContainer != null)
                    {
                        var badge = _agentUiRenderer.CreateTerminalBadge(statusState, this.Resources, out var acceptBtn, out var revertBtn);
                        string turnCheckpointId = _lastTurnCheckpointId;
                        
                        // Only show the Accept / Revert buttons if we have pending changes.
                        if (acceptBtn != null)
                        {
                            if (_lastStagedChanges == null || _lastStagedChanges.Count == 0)
                            {
                                acceptBtn.Visibility = Visibility.Collapsed;
                            }
                            else
                            {
                                acceptBtn.Click += (s, ev) => BtnAcceptAll_Click(s, ev);
                            }
                        }

                        if (revertBtn != null)
                        {
                            if (string.IsNullOrEmpty(turnCheckpointId) || !TurnCheckpointService.Instance.HasCheckpoint(turnCheckpointId))
                            {
                                revertBtn.Visibility = Visibility.Collapsed;
                            }
                            else
                            {
                                revertBtn.Click += (s, ev) =>
                                {
                                    revertBtn.IsEnabled = false;
                                    _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                                    {
                                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                                        int reverted = await TurnCheckpointService.Instance.RevertCheckpointAsync(turnCheckpointId);
                                        revertBtn.Content = reverted > 0 ? "Reverted" : "No changes";
                                        if (acceptBtn != null) acceptBtn.Visibility = Visibility.Collapsed;
                                        ReviewPanel.Visibility = Visibility.Collapsed;
                                        if (_lastTurnCheckpointId == turnCheckpointId)
                                        {
                                            _lastTurnCheckpointId = null;
                                            _lastStagedChanges = null;
                                        }
                                        AppendAIBubble($"Reverted {reverted} {(reverted == 1 ? "file" : "files")} to pre-turn checkpoint.");
                                    });
                                };
                            }
                        }

                        _agentTurnContainer.Children.Add(badge);
                    }
                    
                    _agentCurrentContainer = null;
                    SetStreaming(false);
                }
                DebouncedScrollToEnd();
            });
        }
        private void QuickAction_Click(object sender, RoutedEventArgs e)
        {
            var btn = (Button)sender;
            var action = btn.Tag?.ToString() ?? string.Empty;
            _ = HandleQuickActionAsync(action);
        }

        private void HeroCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string action)
            {
                if (action == "team_prompt")
                {
                    if (WelcomePanel != null) WelcomePanel.Visibility = Visibility.Collapsed;
                    TxtInput.Text = "/team ";
                    TxtInput.CaretIndex = TxtInput.Text.Length;
                    TxtInput.Focus();
                    return;
                }
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        string selection = await TryGetEditorSelectionAsync().ConfigureAwait(false);
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (!string.IsNullOrWhiteSpace(selection))
                        {
                            _ = HandleQuickActionAsync(action, selection);
                        }
                        else
                        {
                            TxtInput.Text = $"/{action} ";
                            TxtInput.Focus();
                            TxtInput.CaretIndex = TxtInput.Text.Length;
                        }
                    }
                    catch (Exception ex)
                    {
                        LocalPilotLogger.LogError($"[Chat] Error in HeroCard_Click for {action}", ex);
                    }
                });
            }
        }


        private async Task HandleQuickActionAsync(string action, string preCapturedSelection = null)
        {
            if (string.IsNullOrEmpty(action)) return;
            _currentAction = action;
            _sessionViewModel.CurrentAction = action;
            LocalPilotLogger.Log($"[Chat] Handling Quick Action: {action}");

            try 
            {
                // 1. Resolve Selection
                string selectedCode = preCapturedSelection;
                if (string.IsNullOrWhiteSpace(selectedCode))
                {
                    selectedCode = await TryGetEditorSelectionAsync().ConfigureAwait(false);
                }
                
                if (string.IsNullOrWhiteSpace(selectedCode))
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    AppendAIBubble("**No code selected.** I could not find highlighted code in your editor. Select code and try again.");
                    return;
                }

                _currentAction = action; // 🚀 STORE THE ACTION CONTEXT
                _lastAuthoringCode = selectedCode; // 🛡️ Buffer for Diff View logic

                // 2. Prepare Prompt
                string prompt = BuildActionPrompt(action, selectedCode);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (_history.Count == 0 && WelcomePanel.Visibility == Visibility.Visible)
                    WelcomePanel.Visibility = Visibility.Collapsed;
                
                // 3. UI Update: Show the user's request with context for visual clarity
                string fileName = string.Empty;
                try {
                    var doc = await VS.Documents.GetActiveDocumentViewAsync();
                    if (doc != null) fileName = System.IO.Path.GetFileName(doc.FilePath);
                } catch { }

                TxtInput.Clear();

                // 🚀 SLEEK QUICK-ACTION CARD: Clean action pill + filename + monospace snippet (no raw ** or >)
                AppendQuickActionBubble(action, fileName, selectedCode);
                
                // 4. Trigger Agent Task with specialized model
                string specializedModel = GetActionModel(action);
                await RunAgentTaskAsync(prompt, specializedModel);
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError($"Critical error in HandleQuickAction (action: {action})", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                AppendAIBubble($"❌ A critical error occurred: {ex.Message}");
            }
        }

        private string GetActionModel(string action)
        {
            var s = LocalPilotSettings.Instance;
            return action switch
            {
                "explain"  => s.ExplainModel,
                "refactor" => s.RefactorModel,
                "document" => s.DocModel,
                "review"   => s.ReviewModel,
                _          => s.ChatModel
            };
        }

        private string BuildActionPrompt(string action, string code)
        {
            var s = LocalPilotSettings.Instance;
            bool hasCode = !string.IsNullOrWhiteSpace(code);
            string codeBlock = hasCode ? $"\n\n```\n{code}\n```" : "(no code selected)";

            string templateName = action switch
            {
                "explain"  => "ExplainPrompt",
                "refactor" => "RefactorPrompt",
                "document" => "DocumentPrompt",
                "review"   => "ReviewPrompt",
                "fix"      => "FixPrompt",
                "test"     => "TestPrompt",
                _          => null
            };

            if (templateName == null) return string.Empty;
            return PromptLoader.GetPrompt(templateName, new Dictionary<string, string> { { "codeBlock", codeBlock } });
        }

        private async Task<string> TryGetEditorSelectionAsync()
        {
            LocalPilotLogger.Log("[Chat] TryGetEditorSelectionAsync starting...");
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                var dte = Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(global::EnvDTE.DTE)) as global::EnvDTE.DTE;

                // 1. DTE ActiveWindow
                if (dte?.ActiveWindow?.Document?.Selection is global::EnvDTE.TextSelection sel1 && !string.IsNullOrWhiteSpace(sel1.Text))
                {
                    LocalPilotLogger.Log("[Chat] Found selection via DTE.ActiveWindow");
                    return sel1.Text;
                }

                // 2. DTE ActiveDocument
                if (dte?.ActiveDocument?.Selection is global::EnvDTE.TextSelection sel2 && !string.IsNullOrWhiteSpace(sel2.Text))
                {
                    LocalPilotLogger.Log("[Chat] Found selection via DTE.ActiveDocument");
                    return sel2.Text;
                }

                // 3. Toolkit fallback
                try
                {
                    var docView = await VS.Documents.GetActiveDocumentViewAsync();
                    if (docView?.TextView?.Selection != null)
                    {
                        var selection = docView.TextView.Selection.SelectedSpans.Count > 0 
                                        ? docView.TextView.Selection.SelectedSpans[0].GetText() 
                                        : string.Empty;
                        if (!string.IsNullOrEmpty(selection)) return selection;
                    }
                } catch { /* ignore toolkit failures */ }
                
                return string.Empty;
            }
            catch { return string.Empty; }
        }

        // ── Streaming response ────────────────────────────────────────────────

        // ── UI helpers ────────────────────────────────────────────────────────
        //
        //  Design language: GitHub Copilot / Antigravity parity
        //  • User  → right-aligned, rounded, very subtle background tint, NO visible border
        //  • AI    → left-aligned, NO background card, NO border — just text on the panel bg
        //  • Tool  → single-line status chip (icon + italic label, muted accent colour)
        //

        private void AppendUserBubble(string text)
        {
            if (WelcomePanel != null && WelcomePanel.Visibility == Visibility.Visible)
                WelcomePanel.Visibility = Visibility.Collapsed;

            var row = new Grid { Margin = new Thickness(0, 8, 4, 16) };
            
            var bubble = new Border
            {
                Background      = (Brush)this.Resources["LpUserBubbleBgBrush"],
                BorderBrush     = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(14, 14, 2, 14),
                Padding         = new Thickness(14, 10, 14, 10),
                Margin          = new Thickness(60, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            var body = CreateRichTextBox();
            body.FontSize = 12.5;
            SetRichText(body, text);

            bubble.Child = body;
            row.Children.Add(bubble);

            MessagesContainer.Items.Add(row);
            DebouncedScrollToEnd();
            
            // Enter animation
            var slide = new System.Windows.Media.Animation.DoubleAnimation(10, 0, new Duration(TimeSpan.FromSeconds(0.4))) { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } };
            row.RenderTransform = new TranslateTransform();
            row.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }

        private void AppendQuickActionBubble(string action, string fileName, string selectedCode)
        {
            if (WelcomePanel != null && WelcomePanel.Visibility == Visibility.Visible)
                WelcomePanel.Visibility = Visibility.Collapsed;

            var row = new Grid { Margin = new Thickness(0, 8, 4, 16) };

            var bubble = new Border
            {
                Background = (Brush)this.Resources["LpUserBubbleBgBrush"],
                BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14, 14, 2, 14),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(60, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var stack = new StackPanel();
            var header = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            // Action badge pill (e.g. /explain)
            header.Children.Add(new Border
            {
                Background = (Brush)this.Resources["LpAccentBrush"],
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = "/" + action,
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                }
            });

            if (!string.IsNullOrEmpty(fileName))
            {
                header.Children.Add(new TextBlock
                {
                    Text = fileName,
                    Foreground = ThemeWindowFg,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            stack.Children.Add(header);

            // Clean monospace code snippet preview (up to 3 compact lines)
            if (!string.IsNullOrWhiteSpace(selectedCode))
            {
                var rawLines = selectedCode.Replace("\r\n", "\n").Split('\n')
                    .Select(l => l.TrimEnd())
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Take(3)
                    .ToList();

                if (rawLines.Count > 0)
                {
                    string snippet = string.Join("\n", rawLines.Select(l => l.Length > 72 ? l.Substring(0, 69) + "..." : l));
                    int totalLines = selectedCode.Replace("\r\n", "\n").Split('\n').Count(l => !string.IsNullOrWhiteSpace(l));
                    if (totalLines > 3) snippet += $"\n… (+{totalLines - 3} lines)";

                    stack.Children.Add(new Border
                    {
                        Background = (Brush)this.Resources["LpCodeContentBgBrush"],
                        BorderBrush = (Brush)this.Resources["LpAccentBrush"],
                        BorderThickness = new Thickness(2.5, 0, 0, 0),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8, 6, 8, 6),
                        Margin = new Thickness(0, 8, 0, 0),
                        Child = new TextBlock
                        {
                            Text = snippet,
                            FontFamily = new FontFamily("Consolas"),
                            FontSize = 11.5,
                            Foreground = ThemeWindowFg,
                            Opacity = 0.9,
                            TextWrapping = TextWrapping.NoWrap,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    });
                }
            }

            bubble.Child = stack;
            row.Children.Add(bubble);

            MessagesContainer.Items.Add(row);
            DebouncedScrollToEnd();

            var slide = new System.Windows.Media.Animation.DoubleAnimation(10, 0, new Duration(TimeSpan.FromSeconds(0.4))) { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } };
            row.RenderTransform = new TranslateTransform();
            row.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }


        private StackPanel CreateAIHeader(out FrameworkElement statusLabelRef, string status = null)
        {
            statusLabelRef = null;
            var labelRow = new StackPanel
            {
                Orientation         = Orientation.Horizontal,
                Margin              = new Thickness(0, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Left
            };

            // Minimalist Logo (matching header)
            var logo = new Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/LocalPilot;component/Assets/Logo_Concept_Minimalist.png")),
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            labelRow.Children.Add(logo);

            var nameLabel = new TextBlock
            {
                Text              = "LocalPilot",
                FontSize          = 11,
                FontWeight        = FontWeights.SemiBold,
                Foreground        = (Brush)this.Resources["LpMutedFgBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            labelRow.Children.Add(nameLabel);

            if (!string.IsNullOrEmpty(status))
            {
                var statusPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };

                var dotSep = new TextBlock
                {
                    Text = "·  ",
                    FontSize = 11,
                    Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                };
                statusPanel.Children.Add(dotSep);

                // Strip trailing dots since we'll animate them dynamically
                string displayText = status.TrimEnd('.');
                var statusText = new TextBlock
                {
                    Text = displayText,
                    FontSize = 11,
                    FontStyle = FontStyles.Italic,
                    Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                };
                statusPanel.Children.Add(statusText);

                // Animated Dots Container (staggered wave)
                var dotsPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 0, 0)
                };

                for (int i = 0; i < 3; i++)
                {
                    var dot = new TextBlock
                    {
                        Text = ".",
                        FontSize = 12,
                        FontWeight = FontWeights.Bold,
                        FontStyle = FontStyles.Normal,
                        Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0.2
                    };

                    var anim = new DoubleAnimationUsingKeyFrames
                    {
                        Duration = TimeSpan.FromMilliseconds(1200),
                        RepeatBehavior = RepeatBehavior.Forever
                    };

                    double delayMs = i * 200;
                    anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs))));
                    anim.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs + 300))));
                    anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs + 600))));
                    anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1200))));

                    dot.BeginAnimation(UIElement.OpacityProperty, anim);
                    dotsPanel.Children.Add(dot);
                }
                statusPanel.Children.Add(dotsPanel);

                // Live running timer text (ticks 1s, 2s... 3m 5s, 3m 6s)
                var timerBlock = new TextBlock
                {
                    Text = "  0s",
                    FontSize = 11,
                    FontFamily = ConsoleFont,
                    Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0),
                    Opacity = 0.85
                };
                statusPanel.Children.Add(timerBlock);
                _currentTurnTimerText = timerBlock;

                // Breathing pulse animation for the status text
                var pulse = new DoubleAnimation(1.0, 0.4, new Duration(TimeSpan.FromMilliseconds(900)))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                statusText.BeginAnimation(UIElement.OpacityProperty, pulse);

                labelRow.Children.Add(statusPanel);
                statusLabelRef = statusPanel;
            }

            return labelRow;
        }

        private StackPanel AppendAIBubble(string text)
        {
            if (WelcomePanel != null && WelcomePanel.Visibility == Visibility.Visible)
                WelcomePanel.Visibility = Visibility.Collapsed;

            // AI message: minimalist flat layout matching VS Code / Antigravity
            var msgContainer = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };

            string status = string.IsNullOrEmpty(text) ? "thinking" : null;
            var labelRow = CreateAIHeader(out var statusLabel, status);
            msgContainer.Children.Add(labelRow);

            var contentArea = new StackPanel();
            contentArea.Tag = statusLabel; // Store reference for later updates
            
            // 🚀 Reset UI Performance tracking for each new bubble
            _lastRenderedMarkdown = "";
            _lastActiveBlockElement = null;
            _activeBlockType = null;

            if (string.IsNullOrEmpty(text))
            {
                msgContainer.Children.Add(contentArea);
                MessagesContainer.Items.Add(new ListBoxItem { Content = msgContainer, IsHitTestVisible = true });
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    DebouncedScrollToEnd();
                });
                return contentArea;
            }

            RenderFullMarkdown(contentArea, text);
            msgContainer.Children.Add(contentArea);
            MessagesContainer.Items.Add(new ListBoxItem { Content = msgContainer, IsHitTestVisible = true });

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                DebouncedScrollToEnd();
            });

            return contentArea;
        }

        private StackPanel AppendNarrativeBlock()
        {
            // 🛡️ Robustness Check: Ensure we have a turn container to append to
            if (_agentTurnContainer == null)
            {
                StartNewAgentTurn();
            }

            // If still null (unlikely but possible if StartNewAgentTurn failed), bail
            if (_agentTurnContainer == null) return null;

            var container = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
            _agentTurnContainer.Children.Add(container);
            _currentNarrativeContainer = container;

            if (_currentNarrativeLabel != null && _currentNarrativeLabel.Visibility != Visibility.Visible)
            {
                _currentNarrativeLabel.Visibility = Visibility.Visible;
            }

            return container;
        }

        private RichTextBox CreateRichTextBox()
        {
            var accent = (Brush)this.Resources["LpAccentBrush"];
            var selection = (Brush)this.Resources["LpSelectionBrush"];
            var rtb = new RichTextBox
            {
                Background   = Brushes.Transparent,
                Foreground   = ThemeWindowFg,
                BorderThickness = new Thickness(0),
                IsReadOnly   = true,
                FontFamily   = UIFont,
                FontSize     = 13,
                IsDocumentEnabled = true,
                Padding      = new Thickness(0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                ContextMenu  = BuildRichTextBoxContextMenu(),
                SelectionBrush = selection,
                SelectionOpacity = 1,
                CaretBrush = accent,
                FocusVisualStyle = null
            };
            return rtb;
        }

        /// <summary>
        /// Builds a VS-theme-aware right-click context menu for read-only RichTextBox controls
        /// (Copy + Select All). Uses the same VsBrushes keys as the XAML styles.
        /// </summary>
        private ContextMenu BuildRichTextBoxContextMenu()
        {
            Brush menuBg     = ThemeSurface;
            Brush menuBorder = ThemeBorder;
            Brush itemFg     = ThemeWindowFg;
            Brush hoverBg    = (Brush)this.Resources["LpAccentBrush"];
            Brush hoverFg    = Brushes.White;
            Brush sepColor   = ThemeBorder;

            ContextMenu MakeMenu()
            {
                var menu = new ContextMenu
                {
                    Background = menuBg,
                    BorderBrush = menuBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(0, 4, 0, 4)
                };

                // Round corners via the border template
                menu.Template = CreateMenuTemplate();

                menu.Items.Add(MakeMenuItem("Copy",       ApplicationCommands.Copy,      "\uE8C8", itemFg, hoverBg, hoverFg));
                menu.Items.Add(new Separator { Background = sepColor, Margin = new Thickness(4, 2, 4, 2) });
                menu.Items.Add(MakeMenuItem("Select All", ApplicationCommands.SelectAll, "\uE8B3", itemFg, hoverBg, hoverFg));

                return menu;
            }

            return MakeMenu();
        }

        private static ControlTemplate CreateMenuTemplate()
        {
            var template = new ControlTemplate(typeof(ContextMenu));
            var factory  = new FrameworkElementFactory(typeof(Border));
            factory.SetBinding(Border.BackgroundProperty,       new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            factory.SetBinding(Border.BorderBrushProperty,      new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            factory.SetBinding(Border.BorderThicknessProperty,  new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            factory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            var items = new FrameworkElementFactory(typeof(ItemsPresenter));
            factory.AppendChild(items);
            template.VisualTree = factory;
            return template;
        }

        private static MenuItem MakeMenuItem(string header, ICommand command, string icon,
                                             Brush fg, Brush hoverBg, Brush hoverFg)
        {
            var iconBlock = new TextBlock
            {
                Text       = icon,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            };

            var item = new MenuItem
            {
                Header  = header,
                Command = command,
                Icon    = iconBlock,
                Foreground = fg,
                Background = Brushes.Transparent,
                Padding  = new Thickness(28, 6, 20, 6),
                FontSize = 12
            };

            // Hover highlight via triggers
            var style = new Style(typeof(MenuItem));
            var hoverTrigger = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(MenuItem.BackgroundProperty, hoverBg));
            hoverTrigger.Setters.Add(new Setter(MenuItem.ForegroundProperty, hoverFg));
            style.Triggers.Add(hoverTrigger);
            item.Style = style;
            return item;
        }

        /// <summary>
        /// 🚀 ULTRA PERFORMANCE: Incremental Markdown Renderer
        /// Instead of clearing and rebuilding, this identifies the change and appends
        /// directly to the active UI element.
        /// </summary>
        private void RenderMarkdownIncremental(StackPanel container, string md)
        {
            if (container == null || string.IsNullOrEmpty(md) || md == _lastRenderedMarkdown) return;

            // 1. Calculate the 'Delta' (what's new since last render)
            string delta = md.Length > _lastRenderedMarkdown.Length 
                           ? md.Substring(_lastRenderedMarkdown.Length) 
                           : md;

            // 2. Identify the current block context
            bool inCode = md.LastIndexOf("```") > md.LastIndexOf("```", Math.Max(0, md.LastIndexOf("```") - 1)) && !md.EndsWith("```");
            bool inThought = md.LastIndexOf("<thought") > md.LastIndexOf("</thought>");
            string currentType = inCode ? "code" : (inThought ? "thought" : "text");

            // 3. 🚀 MODE TRANSITION DETECTOR
            // If the type changed, or we just started, or if the delta contains a marker that might change structure
            if (currentType != _activeBlockType || container.Children.Count == 0 || delta.Contains("```") || delta.Contains("<thought") || delta.Contains("</thought>"))
            {
                // We have a structural change. Instead of rebuilding everything, we 
                // look at the delta to see if we should start a NEW block.
                
                // If the delta looks like it's starting a code block, create it now.
                if (delta.TrimStart().StartsWith("```") && _activeBlockType == "text")
                {
                    // Start a code block
                    var codeGrid = CreateCodeBlockContainer(delta, out var codeText);
                    container.Children.Add(codeGrid);
                    _lastActiveBlockElement = codeGrid;
                    _activeBlockType = "code";
                }
                else if (delta.TrimStart().StartsWith("<thought") && _activeBlockType == "text")
                {
                    // Start a thought card
                    var thoughtCard = BuildThoughtCard(""); // Initial empty
                    container.Children.Add(thoughtCard);
                    _lastActiveBlockElement = thoughtCard;
                    _activeBlockType = "thought";
                }
                else if ((delta.Contains("```") || delta.Contains("</thought>")) && _activeBlockType != "text")
                {
                    // Block ended. Fallback to full render for the tail to ensure perfect closing.
                    // This is O(N) but only happens once per block transition, not every frame.
                    RenderFullMarkdown(container, md);
                    _activeBlockType = "text"; 
                }
                else if (container.Children.Count == 0 || _lastActiveBlockElement == null)
                {
                    // First element or lost context
                    var rtb = CreateRichTextBox();
                    container.Children.Add(rtb);
                    _lastActiveBlockElement = rtb;
                    _activeBlockType = "text";
                    AppendToRichTextBox(rtb, delta);
                }
                else
                {
                    // Append to existing, whatever it is
                    AppendToActiveElement(delta);
                }
            }
            else
            {
                // 🚀 LIVE FORMATTED STREAMING: For text blocks containing markdown or newlines, render formatted markdown
                // (throttled by the 32ms/150ms UI cycle) so headings, bold, and inline code never appear as raw ### or **!
                if (_activeBlockType == "text" &&
                    (md.Contains("#") || md.Contains("**") || md.Contains("`") || delta.Contains("\n")) &&
                    (DateTime.Now - _lastUiUpdateTime).TotalMilliseconds > 150)
                {
                    _lastUiUpdateTime = DateTime.Now;
                    RenderFullMarkdown(container, md);
                }
                else
                {
                    AppendToActiveElement(delta);
                }
            }

            _lastRenderedMarkdown = md;
            
            // Smoothed scrolling
            if ((DateTime.Now.Ticks / 10000 - _lastScrollTime) > 100)
            {
                DebouncedScrollToEnd();
                _lastScrollTime = DateTime.Now.Ticks / 10000;
            }
        }

        private void AppendToActiveElement(string delta)
        {
            if (_lastActiveBlockElement is RichTextBox rtb)
            {
                AppendToRichTextBox(rtb, delta);
            }
            else if (_lastActiveBlockElement is Grid codeGrid)
            {
                // Find the TextBlock or RTB inside the code grid
                var border = codeGrid.Children.OfType<Border>().LastOrDefault();
                if (border?.Child is RichTextBox codeRtb) AppendToRichTextBox(codeRtb, delta);
            }
            else if (_lastActiveBlockElement is StackPanel thoughtPanel && thoughtPanel.Tag is RichTextBox thoughtRtb)
            {
                AppendToRichTextBox(thoughtRtb, delta);
            }
        }

        private Grid CreateCodeBlockContainer(string startMarker, out RichTextBox rtb)
        {
            string lang = "CODE";
            if (startMarker.Length > 3)
            {
                string suffix = startMarker.Substring(3).Trim();
                if (!string.IsNullOrEmpty(suffix)) lang = suffix.Split('\n')[0].ToUpper();
            }

            var codeGrid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
            codeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            codeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var headerBar = new Border
            {
                Background = (Brush)this.Resources["LpCodeHeaderBgBrush"],
                BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(1, 1, 1, 0),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Padding = new Thickness(12, 4, 8, 4)
            };
            headerBar.Child = new TextBlock { Text = lang, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = (Brush)this.Resources["LpMutedFgBrush"] };
            Grid.SetRow(headerBar, 0);
            codeGrid.Children.Add(headerBar);

            var contentBorder = new Border
            {
                Background = (Brush)this.Resources["LpCodeContentBgBrush"],
                BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0, 0, 6, 6),
                Padding = new Thickness(12)
            };
            rtb = CreateRichTextBox();
            contentBorder.Child = rtb;
            Grid.SetRow(contentBorder, 1);
            codeGrid.Children.Add(contentBorder);

            return codeGrid;
        }

        private void AppendToRichTextBox(RichTextBox rtb, string text)
        {
            var para = rtb.Document.Blocks.LastBlock as Paragraph;
            if (para == null)
            {
                para = new Paragraph { Margin = new Thickness(0) };
                rtb.Document.Blocks.Add(para);
            }
            para.Inlines.Add(new Run(text));
        }

        private void RenderFullMarkdown(StackPanel container, string md)
        {
            if (container == null || string.IsNullOrEmpty(md)) return;
            container.Children.Clear();
            _lastActiveBlockElement = null; // Reset tracking

            // 🎨 Theme-Aware Resolution
            var accentBrush = (Brush)this.Resources["LpAccentBrush"];
            var mutedBrush = (Brush)this.Resources["LpMutedFgBrush"];

            // 1. PROJECT CONTEXT INDICATOR (v2.0)
            if (md.Contains("--- PROJECT_SOURCE_CONTEXT ---"))
            {
                var indicator = new Border
                {
                    Background = (Brush)this.Resources["LpBannerBgBrush"],
                    BorderBrush = accentBrush,
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 4, 0, 16),
                    CornerRadius = new CornerRadius(2)
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock { Text = "\uE945", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Foreground = accentBrush, Margin = new Thickness(0,0,6,0), VerticalAlignment = VerticalAlignment.Center });
                sp.Children.Add(new TextBlock { Text = "PROJECT INTELLIGENCE ACTIVE", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = accentBrush, VerticalAlignment = VerticalAlignment.Center });
                indicator.Child = sp;
                container.Children.Add(indicator);
            }

            // 📸 SHARED REGEX FOR BLOCKS (interleaved)
            var blockRegex = new System.Text.RegularExpressions.Regex(@"(```[\s\S]*?(?:```|$))|(<thought[^>]*>[\s\S]*?(?:</thought>|$))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var matches = blockRegex.Matches(md);
            int lastIndex = 0;

            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string textPart = md.Substring(lastIndex, match.Index - lastIndex);
                if (!string.IsNullOrWhiteSpace(textPart))
                {
                    var rtb = CreateRichTextBox();
                    RenderMarkdown(rtb, textPart);
                    container.Children.Add(rtb);
                    _lastActiveBlockElement = rtb;
                }

                string block = match.Value;

                // ── THOUGHT BLOCK ──────────────────────────────────────────
                if (block.StartsWith("<thought", StringComparison.OrdinalIgnoreCase))
                {
                    string content = System.Text.RegularExpressions.Regex.Replace(block, @"^<thought[^>]*>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    content = System.Text.RegularExpressions.Regex.Replace(content, @"</thought>$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
                    
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        // 🛡️ GLOBAL TURN DEDUPLICATION: Check if this exact thought exists anywhere in the current turn container
                        bool isDuplicate = false;
                        if (_agentTurnContainer != null)
                        {
                            isDuplicate = GetAllChildren(_agentTurnContainer)
                                          .OfType<StackPanel>()
                                          .Any(sp => sp.Tag is RichTextBox rtb && GetRichText(rtb).Trim() == content);
                        }

                        if (!isDuplicate)
                        {
                            var thoughtCard = BuildThoughtCard(content);
                            container.Children.Add(thoughtCard);
                            _lastActiveBlockElement = thoughtCard;
                        }
                    }
                }
                // ── CODE BLOCK ─────────────────────────────────────────────
                else if (block.StartsWith("```"))
                {
                    string rawCode = block.Trim('`', ' ', '\n', '\r');
                    string lang = "CODE";
                    string cleanCode = rawCode;
                    int firstNewline = rawCode.IndexOf('\n');
                    if (firstNewline >= 0)
                    {
                        string firstLine = rawCode.Substring(0, firstNewline).Trim();
                        if (!string.IsNullOrEmpty(firstLine) && !firstLine.Contains(" ") && !firstLine.Contains("\n"))
                        {
                            lang = firstLine.ToUpper();
                            cleanCode = rawCode.Substring(firstNewline + 1).Trim();
                        }
                    }
                    cleanCode = cleanCode.Trim();
                    
                    // 🛡️ EMPTY OR TOOL CALL SUPPRESSION:
                    // If the code block is empty or contains a JSON tool call,
                    // we don't render it in the narrative bubble (it's handled by activity rows).
                    if (string.IsNullOrWhiteSpace(cleanCode)) continue;
                    if (lang == "JSON" && cleanCode.Trim().StartsWith("{") && cleanCode.Contains("\"name\"")) continue;

                    var codeGrid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
                    codeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    codeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    var headerBar = new Border
                    {
                        Background = (Brush)this.Resources["LpCodeHeaderBgBrush"],
                        BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                        BorderThickness = new Thickness(1, 1, 1, 0),
                        CornerRadius = new CornerRadius(6, 6, 0, 0),
                        Padding = new Thickness(12, 4, 8, 4)
                    };
                    var headerStack = new DockPanel { LastChildFill = false };
                    headerStack.Children.Add(new TextBlock { Text = lang, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center });
                    
                    var copyBtn = new Button { 
                        Style = (Style)this.FindResource("IconButtonStyle"), 
                        Width = double.NaN,
                        Height = double.NaN,
                        ToolTip = "Copy code to clipboard",
                        VerticalAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(8, 4, 8, 4)
                    };
                    DockPanel.SetDock(copyBtn, Dock.Right);
                    var copyStack = new StackPanel { Orientation = Orientation.Horizontal };
                    copyStack.Children.Add(new TextBlock { Text = "\uE8C8", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Margin = new Thickness(0,0,6,0), VerticalAlignment = VerticalAlignment.Center });
                    var copyText = new TextBlock { Text = "COPY", FontSize = 8, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
                    copyStack.Children.Add(copyText);
                    copyBtn.Content = copyStack;
                    copyBtn.Click += (s, e) => {
                        try
                        {
                            Clipboard.SetText(cleanCode);
                            copyText.Text = "COPIED!";
                            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () => {
                                await Task.Delay(2000);
                                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                                copyText.Text = "COPY";
                            });
                        }
                        catch { }
                    };
                    headerStack.Children.Add(copyBtn);

                    if ((_currentAction == "refactor" || _currentAction == "fix") && !string.IsNullOrEmpty(_lastAuthoringCode))
                    {
                        var diffBtn = new Button { 
                            Style = (Style)this.FindResource("IconButtonStyle"), 
                            Width = double.NaN,
                            Height = double.NaN,
                            ToolTip = "Preview changes in Side-by-Side Diff",
                            VerticalAlignment = VerticalAlignment.Center,
                            Padding = new Thickness(8, 4, 8, 4),
                            Margin = new Thickness(0, 0, 8, 0)
                        };
                        DockPanel.SetDock(diffBtn, Dock.Right);
                        var diffStack = new StackPanel { Orientation = Orientation.Horizontal };
                        diffStack.Children.Add(new TextBlock { Text = "\uEABE", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Margin = new Thickness(0,0,6,0), VerticalAlignment = VerticalAlignment.Center });
                        diffStack.Children.Add(new TextBlock { Text = "PREVIEW DIFF", FontSize = 8, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
                        diffBtn.Content = diffStack;
                        diffBtn.Click += (s, e) => { _ = OpenDiffViewAsync(_lastAuthoringCode, cleanCode); };
                        headerStack.Children.Add(diffBtn);

                        var applyBtn = new Button { 
                            Style = (Style)this.FindResource("IconButtonStyle"), 
                            ToolTip = "Apply these changes to your editor",
                            VerticalAlignment = VerticalAlignment.Center,
                            Padding = new Thickness(6, 2, 6, 2),
                            Margin = new Thickness(0, 0, 8, 0)
                        };
                        DockPanel.SetDock(applyBtn, Dock.Right);
                        var applyStack = new StackPanel { Orientation = Orientation.Horizontal };
                        applyStack.Children.Add(new TextBlock { Text = "\uE8FB", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Foreground = accentBrush, Margin = new Thickness(0,0,6,0), VerticalAlignment = VerticalAlignment.Center });
                        applyStack.Children.Add(new TextBlock { Text = "APPLY", FontSize = 8, FontWeight = FontWeights.Bold, Foreground = accentBrush, VerticalAlignment = VerticalAlignment.Center });
                        applyBtn.Content = applyStack;
                        applyBtn.Click += (s, e) => { _ = ApplyRefactoredCodeAsync(cleanCode); };
                        headerStack.Children.Add(applyBtn);
                    }

                    headerBar.Child = headerStack;
                    Grid.SetRow(headerBar, 0);
                    codeGrid.Children.Add(headerBar);

                    var contentBorder = new Border
                    {
                        Background = (Brush)this.Resources["LpCodeContentBgBrush"],
                        BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(0, 0, 6, 6),
                        Padding = new Thickness(12)
                    };
                    var codeRtb = CreateRichTextBox();
                    if (codeRtb.Document.Blocks.FirstBlock is Paragraph p) HighlightCode(p, cleanCode);
                    else SetRichText(codeRtb, cleanCode);
                    contentBorder.Child = codeRtb;
                    Grid.SetRow(contentBorder, 1);
                    codeGrid.Children.Add(contentBorder);

                    container.Children.Add(codeGrid);
                }

                lastIndex = match.Index + match.Length;
            }

            if (lastIndex < md.Length)
            {
                string textTail = md.Substring(lastIndex);
                if (!string.IsNullOrWhiteSpace(textTail))
                {
                    var rtbTail = CreateRichTextBox();
                    RenderMarkdown(rtbTail, textTail);
                    container.Children.Add(rtbTail);
                }
            }
        }

        // ── Markdown rendering for RichTextBox ───────────────────────────────
        private void RenderMarkdown(RichTextBox rtb, string md)
        {
            if (string.IsNullOrEmpty(md)) return;
            rtb.Document.Blocks.Clear();

            var lines = md.Split(new[] { "\n", "\r\n" }, StringSplitOptions.None);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) 
                {
                    rtb.Document.Blocks.Add(new Paragraph { Margin = new Thickness(0), FontSize = 4 });
                    continue;
                }

                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 1) };

                // 1. Headings (# ## ### ####)
                if (trimmed.StartsWith("#"))
                {
                    int level = 0;
                    while (level < trimmed.Length && trimmed[level] == '#') level++;
                    
                    var headerText = trimmed.Substring(level).Trim();
                    paragraph.FontSize = level == 1 ? 18 : (level == 2 ? 16 : (level == 3 ? 14 : 13));
                    paragraph.FontWeight = FontWeights.SemiBold;
                    paragraph.Foreground = ThemeWindowFg;
                    paragraph.Margin = new Thickness(0, 6, 0, 3);
                    RenderInlineMarkdown(paragraph, headerText);
                }
                // 2. Lists (- * 1.)
                else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || (trimmed.Length > 2 && char.IsDigit(trimmed[0]) && trimmed[1] == '.'))
                {
                    paragraph.Margin = new Thickness(12, 1, 0, 2);
                    string listContent = (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
                        ? "•  " + trimmed.Substring(2)
                        : trimmed;
                    RenderInlineMarkdown(paragraph, listContent);
                }
                // 3. Normal Paragraph
                else
                {
                    RenderInlineMarkdown(paragraph, line);
                }

                rtb.Document.Blocks.Add(paragraph);
            }
        }

        private void RenderInlineMarkdown(Paragraph p, string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            // 🚀 ADVANCED INLINE ENGINE: Supports Bold, Italic, Code, and Smart-Heuristic Identifiers
            // Pattern: Bold-Italic (***), Bold (**), Italic (*), Code (`), Technical Identifiers (PascalCase/camelCase/snake_case)
            var pattern = @"(\*\*\*|\*\*|\*|`|\b(?:[a-zA-Z_]\w+\.[a-zA-Z_]\w+|[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]+)+|[a-z]+(?:[A-Z][a-z0-9]+)+|[a-zA-Z_]\w*_\w+)\b)";
            var tokens = System.Text.RegularExpressions.Regex.Split(text, pattern).Where(t => !string.IsNullOrEmpty(t)).ToList();
            
            bool isBold = false;
            bool isItalic = false;
            bool isCode = false;

            foreach (var token in tokens)
            {
                if (token == "***") { isBold = !isBold; isItalic = !isItalic; continue; }
                if (token == "**") { isBold = !isBold; continue; }
                if (token == "*") { isItalic = !isItalic; continue; }
                if (token == "`") { isCode = !isCode; continue; }

                var run = new Run(token);
                bool shouldHighlightTechnical = false;

                // 🧠 SMART HEURISTIC: Catch technical terms even if AI missed backticks
                if (!isBold && !isItalic && !isCode) 
                {
                    // Check if token matches technical identifier pattern (excluding common words)
                    if (System.Text.RegularExpressions.Regex.IsMatch(token, @"^([a-zA-Z_]\w+\.[a-zA-Z_]\w+|[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]+)+|[a-z]+(?:[A-Z][a-z0-9]+)+|[a-zA-Z_]\w*_\w+)$"))
                    {
                        shouldHighlightTechnical = true;
                    }
                }

                if (isBold) run.FontWeight = FontWeights.Bold;
                if (isItalic) run.FontStyle = FontStyles.Italic;
                
                if (isCode || shouldHighlightTechnical)
                {
                    run.FontFamily = ConsoleFont;
                    run.Foreground = (Brush)this.Resources["LpKeywordFgBrush"];
                    // Avoid Run.Background here — it composited as opaque black blobs in the VS-hosted viewer.
                    if (shouldHighlightTechnical)
                    {
                        run.FontWeight = FontWeights.SemiBold;
                    }
                }
                else
                {
                    run.Foreground = ThemeWindowFg;
                }
                p.Inlines.Add(run);
            }
        }

        private static readonly string[] Keywords = {
            "public", "private", "protected", "internal", "static", "void", "async", "await", "task",
            "class", "namespace", "using", "var", "string", "int", "bool", "return", "if", "else",
            "foreach", "for", "while", "switch", "case", "break", "new", "try", "catch", "finally",
            "throw", "override", "virtual", "abstract", "get", "set", "interface", "enum", "decimal",
            "double", "float", "long", "short", "byte", "object", "sealed", "partial", "readonly",
            "ref", "out", "in", "params", "is", "as", "true", "false", "null", "this", "base",
            "typeof", "sizeof", "lock", "checked", "unchecked", "unsafe", "stackalloc", "fixed",
            "extern", "delegate", "event", "struct", "record", "where", "yield"
        };

        private void HighlightCode(Paragraph p, string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            p.Inlines.Clear();
            
            // 🎨 Theme-Aware Syntax Palette (Dynamic lookup from Resources)
            var brushKw      = (Brush)this.Resources["LpCodeKwBrush"]      ?? new SolidColorBrush(Color.FromRgb(0x56, 0x9C, 0xD6));
            var brushComment = (Brush)this.Resources["LpCodeCommentBrush"] ?? new SolidColorBrush(Color.FromRgb(0x6A, 0x99, 0x55));
            var brushStr     = (Brush)this.Resources["LpCodeStringBrush"]  ?? new SolidColorBrush(Color.FromRgb(0xD6, 0x9D, 0x85));
            var brushNum     = (Brush)this.Resources["LpCodeNumberBrush"]  ?? new SolidColorBrush(Color.FromRgb(0xB5, 0xCE, 0xA8));
            var brushType    = (Brush)this.Resources["LpCodeTypeBrush"]    ?? new SolidColorBrush(Color.FromRgb(0x4E, 0xC9, 0xB0));
            var brushMethod  = (Brush)this.Resources["LpCodeMethodBrush"]  ?? new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xAA));
            var brushNormal  = ThemeWindowFg ?? Brushes.White;

            var lines = code.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            
            // Enhanced Regex for proper tokenization: 
            // Groups: 1=Comment, 2=String, 3=Number, 4=TypePre (Upper), 5=MethodPre (word before '('), 6=Word
            var regex = new System.Text.RegularExpressions.Regex(
                @"(//.*?$)|("".*?""|'.*?')|(\b\d+\b)|(\b[A-Z]\w*\b)|(\b\w+(?=\s*\())|(\b\w+\b)", 
                System.Text.RegularExpressions.RegexOptions.Compiled);

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                int lastPos = 0;
                
                var matches = regex.Matches(line);
                foreach (System.Text.RegularExpressions.Match match in matches)
                {
                    // Add plain text between matches (operators, spaces, etc.)
                    if (match.Index > lastPos)
                    {
                        p.Inlines.Add(new Run(line.Substring(lastPos, match.Index - lastPos)) { 
                            Foreground = brushNormal, FontFamily = ConsoleFont, FontSize = 12 
                        });
                    }

                    var token = match.Value;
                    var run = new Run(token) { FontFamily = ConsoleFont, FontSize = 12 };

                    if (match.Groups[1].Success)      run.Foreground = brushComment;
                    else if (match.Groups[2].Success) run.Foreground = brushStr;
                    else if (match.Groups[3].Success) run.Foreground = brushNum;
                    else if (match.Groups[5].Success) run.Foreground = brushMethod;
                    else if (match.Groups[4].Success) run.Foreground = brushType;
                    else if (Keywords.Contains(token)) run.Foreground = brushKw;
                    else run.Foreground = brushNormal;

                    p.Inlines.Add(run);
                    lastPos = match.Index + match.Length;
                }

                if (lastPos < line.Length)
                {
                    p.Inlines.Add(new Run(line.Substring(lastPos)) { 
                        Foreground = brushNormal, FontFamily = ConsoleFont, FontSize = 12 
                    });
                }

                if (i < lines.Length - 1) p.Inlines.Add(new LineBreak());
            }
        }

        private void SetRichText(RichTextBox rtb, string text)
        {
            rtb.Document.Blocks.Clear();
            var para = new Paragraph(new Run(text)) { Margin = new Thickness(0) };
            rtb.Document.Blocks.Add(para);
        }

        private void TrimHistory()
        {
            // 1. Data history trimming (what goes to AI)
            int maxHistory = LocalPilotSettings.Instance.ChatHistoryMaxItems * 2; // user+ai pairs
            while (_history.Count > maxHistory + 1) // keep system message [0]
                _history.RemoveAt(1);

            // 2. UI tree pruning (what stays in WPF memory)
            // Each message adds one 'Border' to MessagesContainer.
            // Keeping too many UI elements causes high RAM usage and lag.
            const int maxUiElements = 50; 
            while (MessagesContainer.Items.Count > maxUiElements)
            {
                MessagesContainer.Items.RemoveAt(0);
            }
        }

        private void SetStreaming(bool streaming, string modelName = null)
        {
            void Apply()
            {
                _isStreaming = streaming;
                string model = modelName ?? LocalPilotSettings.Instance.ChatModel;
                var streamingState = _agentTurnCoordinator.BuildStreamingState(streaming, model);

                _sessionViewModel.IsStreaming = streamingState.IsStreaming;
                _sessionViewModel.IsInputEnabled = streamingState.IsInputEnabled;
                _sessionViewModel.InputOpacity = streamingState.InputOpacity;

                BtnSend.Visibility = Visibility.Visible;

                if (streaming)
                {
                    _taskStopwatch.Restart();
                    _lastFormattedElapsed = null;
                    _streamingTimer.Start();
                    AgentStatusBar.Visibility = streamingState.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
                    _sessionViewModel.AgentTurn.StatusText = streamingState.StatusText;
                    _sessionViewModel.AgentTurn.DetailText = streamingState.DetailText;

                    BtnSendIcon.Data = Geometry.Parse("M6,6h12v12H6z");
                    BtnSendIcon.Fill = (Brush)this.Resources["LpStopBrush"];
                    BtnSend.ToolTip = "Stop (Esc)";
                    BtnSend.Background = (Brush)this.Resources["LpMenuBgBrush"];
                    BtnSend.BorderBrush = (Brush)this.Resources["LpStopBrush"];
                    BtnSend.BorderThickness = new Thickness(1.0);
                }
                else
                {
                    _taskStopwatch.Stop();
                    _currentTurnTimerText = null;
                    if (TxtAgentTimer != null) TxtAgentTimer.Text = string.Empty;

                    AgentStatusBar.Visibility = Visibility.Collapsed;

                    BtnSendIcon.Data = Geometry.Parse("M12,4L10.59,5.41L16.17,11H4V13H16.17L10.59,18.59L12,20L20,12L12,4Z");
                    BtnSendIcon.Fill = (Brush)this.Resources["LpSendIconBrush"];
                    BtnSend.ToolTip = "Send (Enter)";
                    BtnSend.ClearValue(Button.BackgroundProperty);
                    BtnSend.ClearValue(Button.BorderBrushProperty);
                    BtnSend.ClearValue(Button.BorderThicknessProperty);

                    if (_currentTurnStatusHeader != null)
                    {
                        _currentTurnStatusHeader.Visibility = Visibility.Collapsed;
                        _currentTurnStatusHeader = null;
                    }
                }

                BtnSend.IsEnabled = true;
                BtnClear.IsEnabled = !streaming;
                BtnQuickActions.IsEnabled = !streaming;

                if (!streaming) 
                {
                    _streamingTimer.Stop();
                    // One final flush to ensure nothing is left in the buffer
                    OnStreamingTimerTick(null, null);
                    TxtInput.Focus();
                }
            }

            if (ThreadHelper.CheckAccess())
            {
                Apply();
            }
            else
            {
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Apply();
                });
            }
        }

        // ── Toolbar events ────────────────────────────────────────────────────
        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                try { _cts?.Cancel(); } catch { }
                SetStreaming(false);

                lock (_streamingLock)
                {
                    _streamingBuffer.Clear();
                }
                _currentChunkSb.Clear();
                _currentNarrativeContainer = null;
                _currentActivityContainer = null;
                _lastStagedChanges = null;
                _lastTurnCheckpointId = null;
                InlineDiffService.Instance.ClearAll();

                if (ReviewPanel != null) ReviewPanel.Visibility = Visibility.Collapsed;
                if (ConfirmationPanel != null) ConfirmationPanel.Visibility = Visibility.Collapsed;

                ShowWelcomeMessage();
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError("[Chat] Error clearing conversation", ex);
            }
        }



        public void FireQuickAction(string action, string capturedSelection = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _ = HandleQuickActionAsync(action, capturedSelection);
        }

        private void BtnQuickActions_Click(object sender, RoutedEventArgs e)
        {
            var menu = BtnQuickActions.ContextMenu;
            if (menu == null) return;

            var s = LocalPilotSettings.Instance;
            var capabilities = CapabilityCatalog.All.ToDictionary(c => c.Action, c => c, StringComparer.OrdinalIgnoreCase);

            // In WPF, items in a ContextMenu are not generated as fields for the UserControl.
            // We find them by name or tag to safely toggle visibility.
            foreach (var item in menu.Items)
            {
                if (item is MenuItem mi)
                {
                    string action = mi.Tag?.ToString();
                    if (string.IsNullOrWhiteSpace(action))
                    {
                        mi.Visibility = Visibility.Visible;
                        continue;
                    }

                    if (capabilities.TryGetValue(action, out var capability))
                    {
                        mi.Visibility = capability.IsEnabled(s) ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else
                    {
                        mi.Visibility = Visibility.Visible;
                    }
                }
            }

            menu.PlacementTarget = BtnQuickActions;
            menu.IsOpen = true;
        }



        private void MenuQuickAction_Click(object sender, RoutedEventArgs e)
        {
            var item = (MenuItem)sender;
            var action = item.Tag?.ToString();
            if (string.IsNullOrEmpty(action)) return;

            var mockBtn = new Button { Tag = action };
            QuickAction_Click(mockBtn, new RoutedEventArgs());
        }

        private async Task OpenDiffViewAsync(string leftCode, string rightCode)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                var diffService = Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsDifferenceService)) as Microsoft.VisualStudio.Shell.Interop.IVsDifferenceService;
                if (diffService == null) return;

                // Create temp files for the comparison
                string oldPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LocalPilot_Original.txt");
                string newPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LocalPilot_Refactored.txt");

                System.IO.File.WriteAllText(oldPath, leftCode);
                System.IO.File.WriteAllText(newPath, rightCode);

                diffService.OpenComparisonWindow2(oldPath, newPath, "LocalPilot Refactor: Original vs New", "LocalPilot AI Refactoring", "Original Code", "Improved Code", "Apply AI Refactor", "Close", 0);
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError("Failed to open Diff View", ex);
            }
        }

        private async Task ApplyRefactoredCodeAsync(string newCode)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                var dte = Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
                
                // Elite Focus: Ensure the document is active and visible before applying
                if (dte?.ActiveDocument != null)
                {
                    dte.ActiveDocument.Activate();
                    if (dte.ActiveDocument.Selection is EnvDTE.TextSelection sel)
                    {
                        // Lite version of vsInsertFlagsNone = 0
                        sel.Insert(newCode, 0);
                        
                        LocalPilotLogger.Log("[Chat] Successfully applied AI refactor to editor.");
                        AppendAIBubble("Code was successfully updated in your editor.");
                    }
                }
                else
                {
                    AppendAIBubble("**Editor context lost.** I could not find an active document to apply the changes. Click into your editor and try again.");
                }
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError("Failed to apply refactored code", ex);
                AppendAIBubble($"❌ Failed to apply changes: {ex.Message}");
            }
        }
        private IEnumerable<DependencyObject> GetAllChildren(DependencyObject parent)
        {
            if (parent == null) yield break;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var descendent in GetAllChildren(child))
                {
                    yield return descendent;
                }
            }
        }

        private string GetRichText(RichTextBox rtb)
        {
            if (rtb == null) return string.Empty;
            return new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text;
        }

        private void BtnApprove_Click(object sender, RoutedEventArgs e)
        {
            ConfirmationPanel.Visibility = Visibility.Collapsed;
            _permissionTcs?.TrySetResult(true);
        }

        private void BtnDeny_Click(object sender, RoutedEventArgs e)
        {
            ConfirmationPanel.Visibility = Visibility.Collapsed;
            _permissionTcs?.TrySetResult(false);
        }

        private async Task<bool> HandlePermissionRequestAsync(ToolCallRequest toolCall)
        {
            _permissionTcs = new TaskCompletionSource<bool>();
            
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            
            // 🛡️ Safe Argument Extraction: Prevent KeyNotFoundException
            string GetSafeArg(string key)
            {
                if (toolCall.Arguments == null) return null;
                if (toolCall.Arguments.TryGetValue(key, out var val) && val != null) return val.ToString();
                return null;
            }

            string targetFileArg = GetSafeArg("TargetFile") ?? GetSafeArg("path") ?? GetSafeArg("file") ?? "workspace";
            string resolvedPath = targetFileArg;
            bool isOverwrite = false;
            string targetDisplayName = targetFileArg;

            try
            {
                resolvedPath = _toolRegistry.ResolvePath(targetFileArg);
                isOverwrite = File.Exists(resolvedPath);
                targetDisplayName = System.IO.Path.GetFileName(resolvedPath) ?? targetFileArg;
            }
            catch { /* Best effort display for malformed paths */ }
            
            string actionDescription = isOverwrite 
                ? $"OVERWRITE existing file '{targetDisplayName}'" 
                : $"{toolCall.Name} on {targetDisplayName}";

            TxtConfirmDetail.Text = $"Agent is requesting permission to perform an action:\n\n{actionDescription}\n\nDo you want to allow this?";
            
            ConfirmationPanel.Visibility = Visibility.Visible;
            DebouncedScrollToEnd();

            bool granted = await _permissionTcs.Task;
            if (granted)
            {
                if (toolCall.Arguments == null) toolCall.Arguments = new Dictionary<string, object>();
                if (isOverwrite || toolCall.Name == "write_file" || toolCall.Name == "write_to_file")
                {
                    toolCall.Arguments["overwrite"] = true;
                }
            }
            return granted;
        }
        private void AppendAIBanner(string text, string buttonText, Action onButtonClick, string title = "SMART FIX SUGGESTION")
        {
            // 🛡️ DYNAMIC SUPPRESSION: Don't interrupt the user if the agent is already busy
            if (_isStreaming) return;

            if (WelcomePanel != null && WelcomePanel.Visibility == Visibility.Visible)
                WelcomePanel.Visibility = Visibility.Collapsed;

             var banner = new Border
            {
                Background = (Brush)this.Resources["LpBannerBgBrush"],
                BorderBrush = (Brush)this.Resources["LpMenuBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 8, 0, 8)
            };

            // 🚀 GRID LAYOUT: Required for proper text wrapping in fluid containers
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Icon
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Content
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Actions
            
            // 1. Icon (Shield)
            var icon = new TextBlock
            {
                Text = "\uE73E", // Shield icon
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 18,
                Foreground = (Brush)this.Resources["LpAccentBrush"],
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            // 2. Content Stack (Title + Wrapped Text)
            var contentStack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            contentStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)this.Resources["LpMutedFgBrush"],
                Margin = new Thickness(0, 0, 0, 4)
            });
            contentStack.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)this.Resources["LpWindowFgBrush"],
                LineHeight = 18
            });
            Grid.SetColumn(contentStack, 1);
            grid.Children.Add(contentStack);

            // 3. Action Buttons (Fix + Ignore)
            var buttonStack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            
            var btnIgnore = new Button
            {
                Content = "Ignore",
                Style = (Style)this.Resources["LpSecondaryActionButtonStyle"],
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 4, 10, 4)
            };
            buttonStack.Children.Add(btnIgnore);

            var btnFix = new Button
            {
                Content = buttonText,
                Style = (Style)this.Resources["LpPrimaryActionButtonStyle"],
                Padding = new Thickness(12, 6, 12, 6)
            };
            buttonStack.Children.Add(btnFix);

            Grid.SetColumn(buttonStack, 2);
            grid.Children.Add(buttonStack);

            banner.Child = grid;
            var listItem = new ListBoxItem { Content = banner, IsHitTestVisible = true };
            
            btnIgnore.Click += (s, e) => { MessagesContainer.Items.Remove(listItem); };
            btnFix.Click += (s, e) => {
                MessagesContainer.Items.Remove(listItem);
                onButtonClick();
            };

            MessagesContainer.Items.Add(listItem);
            DebouncedScrollToEnd();
        }

        private void BtnArchitectureGraph_Click(object sender, RoutedEventArgs e)
        {
            string root = _toolRegistry?.WorkspaceRoot;
            var win = new ArchitectureGraphWindow(root);
            win.Show();
        }

        private async Task LoadChatModelsAsync()
        {
            try
            {
                var llm = LlmProviderFactory.GetService();
                var models = await llm.GetAvailableModelsAsync();
                var hw = await HardwareProfileService.Instance.GetSnapshotAsync();
                var taggedModels = new List<(string Model, string RawModel, string Display, string Tooltip)>();
                if (models != null)
                {
                    foreach (var m in models)
                    {
                        LlmProviderFactory.TrySplitQualifiedModel(m, out _, out string rawModel);
                        var (tier, reason) = await HardwareProfileService.Instance.ResolveTierAsync(
                            m, AgentOrchestrator.GetLastTokPerSec(m));
                        string badge = FormatModelBadge(m, tier);
                        string display = string.IsNullOrEmpty(badge) ? rawModel : $"{rawModel}  {badge}";
                        taggedModels.Add((m, rawModel, display, reason));
                    }
                }
                
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                
                CmbChatModelSelector.Items.Clear();
                if (taggedModels.Count == 0)
                {
                    CmbChatModelSelector.Items.Add(new ComboBoxItem { Content = "(No models found)", IsEnabled = false });
                    CmbChatModelSelector.SelectedIndex = 0;
                    UpdateLiveHud(hw, LocalPilotSettings.Instance.ChatModel, 0, null);
                    return;
                }

                string currentChatModel = LocalPilotSettings.Instance.ChatModel;
                LlmProviderFactory.TrySplitQualifiedModel(currentChatModel, out _, out string currentRawModel);
                ComboBoxItem selectedItem = null;

                foreach (var entry in taggedModels)
                {
                    var item = new ComboBoxItem
                    {
                        Content = entry.Display,
                        Tag = entry.Model,
                        ToolTip = entry.Tooltip
                    };
                    CmbChatModelSelector.Items.Add(item);
                    
                    if (entry.Model.Equals(currentChatModel, StringComparison.OrdinalIgnoreCase) ||
                        (selectedItem == null && !string.IsNullOrEmpty(currentRawModel) &&
                         entry.RawModel.Equals(currentRawModel, StringComparison.OrdinalIgnoreCase)))
                    {
                        selectedItem = item;
                    }
                }

                if (selectedItem != null)
                {
                    CmbChatModelSelector.SelectedItem = selectedItem;
                }
                else if (CmbChatModelSelector.Items.Count > 0)
                {
                    CmbChatModelSelector.SelectedIndex = 0;
                }

                UpdateLiveHud(hw, currentChatModel, 0, AgentOrchestrator.GetLastTokPerSec(currentChatModel));
            }
            catch (Exception ex)
            {
                LocalPilotLogger.LogError("[Chat] Failed to load chat models list", ex);
            }
        }

        private static string FormatModelBadge(string model, HardwareExecutionTier tier)
        {
            if (string.IsNullOrEmpty(model)) return string.Empty;
            var profile = LlmProviderFactory.ResolveProfileForModel(model);
            string providerLabel = profile?.Name;
            string prefix = !string.IsNullOrWhiteSpace(providerLabel) ? $"{providerLabel} · " : "";

            string baseUrl = profile?.BaseUrl ?? "";
            bool isRemoteCloud = (profile != null && profile.ProviderType == LlmProviderType.OpenAiCompatible &&
                baseUrl.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) < 0 &&
                baseUrl.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) < 0) ||
                model.IndexOf(":cloud", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isRemoteCloud) return $"[{prefix}Cloud]";
            switch (tier)
            {
                case HardwareExecutionTier.CloudOrHighVram:
                    return $"[{prefix}In VRAM]";
                case HardwareExecutionTier.ConstrainedLocal:
                    return $"[{prefix}Offloaded]";
                default:
                    return $"[{prefix}Local]";
            }
        }

        private void UpdateLiveHud(HardwareSnapshot hw, string model, int lastTokens, double? tokPerSec)
        {
            if (TxtLiveHud == null) return;
            var parts = new List<string>();
            if (hw != null && hw.VramTotalMb > 0)
            {
                double usedGb = Math.Max(0, hw.VramTotalMb - hw.VramFreeMb) / 1024.0;
                double totalGb = hw.VramTotalMb / 1024.0;
                parts.Add($"VRAM {usedGb:F1}/{totalGb:F0}GB");
            }
            else if (hw != null && hw.SystemRamTotalMb > 0)
            {
                parts.Add($"RAM {hw.SystemRamAvailableMb / 1024.0:F0}GB free");
            }

            if (tokPerSec.HasValue && tokPerSec.Value > 0.1)
                parts.Add($"{tokPerSec.Value:F1} tok/s");
            if (lastTokens > 0)
                parts.Add($"{lastTokens} tok");

            TxtLiveHud.Text = parts.Count > 0 ? "· " + string.Join(" · ", parts) : string.Empty;
        }

        private void OnOrchestratorLiveTelemetry(string model, int estimatedTokens, double? tokPerSec)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var hw = await HardwareProfileService.Instance.GetSnapshotAsync().ConfigureAwait(false);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                UpdateLiveHud(hw, model, estimatedTokens, tokPerSec);
            });
        }

        private void CmbChatModelSelector_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (CmbChatModelSelector.SelectedItem is ComboBoxItem item)
            {
                string selectedModel = (item.Tag as string) ?? item.Content?.ToString();
                if (!string.IsNullOrEmpty(selectedModel) && !selectedModel.StartsWith("("))
                {
                    if (LocalPilotSettings.Instance.ChatModel != selectedModel)
                    {
                        LocalPilotSettings.Instance.ChatModel = selectedModel;
                        LocalPilot.Options.SettingsPersistence.Save(LocalPilotSettings.Instance);
                        LocalPilotLogger.Log($"[Chat] Switched Chat Model to: {selectedModel}", LogCategory.UI);
                    }
                    OnOrchestratorLiveTelemetry(selectedModel, 0, AgentOrchestrator.GetLastTokPerSec(selectedModel));
                }
            }
        }
    }
}
