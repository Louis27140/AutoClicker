using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AutoClicker.Agent.Capture;
using AutoClicker.Agent.Config;
using AutoClicker.Agent.Detection;
using AutoClicker.Agent.Flows;
using AutoClicker.Agent.Input;
using AutoClicker.Agent.Protocol;
using System.Windows.Media;
// Disambiguate WPF vs WinForms types
using Brush           = System.Windows.Media.Brush;
using Color           = System.Windows.Media.Color;
using MessageBox      = System.Windows.MessageBox;
using TabControl      = System.Windows.Controls.TabControl;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace AutoClicker.Agent.UI;

public partial class AgentWindow : Window
{
    // -- Config ------------------------------------------------------------------
    private readonly AgentSettings _cfg = new();

    // -- Session-lifetime components ----------------------------------------------
    private XInputGamepad?        _gamepad;
    private InputPollingRecorder? _recorder;
    private TemplateDetector?     _detector;
    private OcrDetector?          _ocr;
    private FlowRecorder?         _flowRecorder;
    private FlowRunner?           _flowRunner;
    private PipelineRunner?       _pipelineRunner;
    private TrayManager?          _tray;
    private CancellationTokenSource _appCts = new();

    // -- Capture-lifetime components ----------------------------------------------
    private ICapture? _capture;
    private Win32Input? _input;
    private IntPtr _capturedHwnd = IntPtr.Zero;
    private CancellationTokenSource _captureCts = new();
    private Task _captureTask = Task.CompletedTask;

    // -- Editor state --------------------------------------------------------------
    private readonly ObservableCollection<FlowAction> _editorSteps = new();
    private FlowAction? _currentEditStep;
    private bool _suppressEditEvents;
#pragma warning disable CS0414
    private bool _editorDirty;
#pragma warning restore CS0414
    private string _editorOriginalSlug = "";
    private string _editorCurrentName  = "";

    // -- Pipeline state -----------------------------------------------------------
    private readonly ObservableCollection<PipelineStep> _pipelineSteps = new();

    // -- Template live-score state ------------------------------------------------
    private readonly ObservableCollection<TemplateScoreItem> _templateScores = new();
    private readonly ConcurrentDictionary<string, float>     _liveScores     = new();
    private volatile bool _liveScoreEnabled;
    private long _nextScoreMs;

    // -- UI state -----------------------------------------------------------------
    private record WindowItem(IntPtr Hwnd, string Title, string ProcessName)
    {
        public override string ToString() =>
            Hwnd == IntPtr.Zero ? "(Full monitor)" : $"{Title}  [{ProcessName}]";
    }

    private long _frameCount;
    private long _lastFpsFrames;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _fpsTimer    = new() { Interval = TimeSpan.FromSeconds(1) };

    // -- Init ---------------------------------------------------------------------

    public AgentWindow()
    {
        InitializeComponent();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _tray = new TrayManager(this);

        // Detection + flow components
        _detector = new TemplateDetector();
        try   { _ocr = new OcrDetector(); }
        catch { _ocr = null; /* OCR unavailable on this system */ }
        _flowRecorder = new FlowRecorder(
            _cfg.FlowsDir,
            _cfg.PostVerifyTimeoutSeconds,
            _cfg.PostVerifyFallbackSteps,
            _cfg.TeachInsertWaits,
            _cfg.TeachMinWaitSeconds);
        _flowRunner   = new FlowRunner(
            detector:         _detector,
            input:            _input ?? new Win32Input(
                () => (0, 0, 1920, 1080),
                _cfg.MoveToClickDelayMs,
                _cfg.MinClickHoldMs,
                _cfg.MinKeyHoldMs,
                _cfg.InputOffsetXPx,
                _cfg.InputOffsetYPx),
            gamepad:          null,
            ensureForeground: () => EnsureWindowForeground(_capturedHwnd),
            defaultPostTimeoutSeconds: _cfg.PostVerifyTimeoutSeconds,
            defaultPostFallbackSteps: _cfg.PostVerifyFallbackSteps,
            ocr:              _ocr);

        _flowRunner.OnStatusChanged += msg => Dispatcher.BeginInvoke(() =>
        {
            ReplayStatusLabel.Text = msg;
            AppendReplayLog(msg);
        });

        _pipelineRunner = new PipelineRunner(
            runner:             _flowRunner,
            recorder:           _flowRecorder,
            detector:           _detector,
            flowsDir:           _cfg.FlowsDir,
            globalTemplatesDir: _cfg.TemplatesDir);

        _pipelineRunner.OnStatusChanged += msg => Dispatcher.BeginInvoke(() =>
        {
            PipelineStatusLabel.Text = msg;
            AppendReplayLog(msg);
        });

        // Load thresholds (must be before LoadDirectory so per-file overrides apply after)
        _detector.LoadThresholds(Path.Combine(_cfg.TemplatesDir, "thresholds.json"));

        // Load global templates if directory exists
        if (Directory.Exists(_cfg.TemplatesDir))
            _detector.LoadDirectory(_cfg.TemplatesDir);

        // Gamepad
        _gamepad = new XInputGamepad();

        // Input recorder
        _recorder = new InputPollingRecorder(
            regionProvider: GetCurrentRegion,
            killVKey:       _cfg.KillVKey);
        _recorder.OnInput += OnRecorderInput;

        // Bind observable collections
        EditorStepsList.ItemsSource   = _editorSteps;
        PipelineStepsList.ItemsSource = _pipelineSteps;
        TemplateScoresList.ItemsSource = _templateScores;

        // Tab-switch handler (enables/disables live scoring)
        MainTabControl.SelectionChanged += MainTabControl_SelectionChanged;

        // Timers
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
        _fpsTimer.Tick += FpsTimer_Tick;
        _fpsTimer.Start();

        // Populate window list
        RefreshWindowList();
        ApplyDefaultSelection();
        UpdateXInputLabel();
        RefreshFlowsListInternal();
        RefreshPipelineLoadCombo();

        InitHotkeys();
        SetMode("IDLE", isIdle: true);
    }

    // -- Window picker -------------------------------------------------------------

    private void RefreshWindowList()
    {
        var sel = WindowCombo.SelectedItem as WindowItem;
        WindowCombo.Items.Clear();
        WindowCombo.Items.Add(new WindowItem(IntPtr.Zero, "(Full monitor)", ""));
        foreach (var (hwnd, title, proc) in WindowCapture.ListVisibleWindows())
        {
            if (title == "AutoClicker Agent") continue;
            WindowCombo.Items.Add(new WindowItem(hwnd, title, proc));
        }
        if (sel is not null)
        {
            foreach (WindowItem item in WindowCombo.Items)
                if (item.Hwnd == sel.Hwnd) { WindowCombo.SelectedItem = item; return; }
        }
        WindowCombo.SelectedIndex = 0;
    }

    private void ApplyDefaultSelection()
    {
        if (!string.IsNullOrEmpty(_cfg.TargetWindowTitle))
        {
            foreach (WindowItem item in WindowCombo.Items)
                if (item.Title.Contains(_cfg.TargetWindowTitle, StringComparison.OrdinalIgnoreCase))
                { WindowCombo.SelectedItem = item; return; }
        }
        else if (!string.IsNullOrEmpty(_cfg.TargetProcessName))
        {
            foreach (WindowItem item in WindowCombo.Items)
                if (item.ProcessName.Equals(_cfg.TargetProcessName, StringComparison.OrdinalIgnoreCase))
                { WindowCombo.SelectedItem = item; return; }
        }
    }

    // -- Capture switching ---------------------------------------------------------

    private async void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WindowCombo.SelectedItem is not WindowItem item) return;
        await SwitchCaptureAsync(item);
    }

    private async Task SwitchCaptureAsync(WindowItem item)
    {
        await _captureCts.CancelAsync();
        try { await _captureTask; } catch { }
        _capture?.Dispose();

        ICapture? newCapture = null;
        try
        {
            newCapture = item.Hwnd == IntPtr.Zero
                ? new DxCapture(_cfg.MonitorIndex)
                : WindowCapture.FromHwnd(item.Hwnd, _cfg.MonitorIndex);
        }
        catch (Exception ex)
        {
            CaptureInfoLabel.Text = $"Capture: ERROR - {ex.Message}";
            return;
        }

        _capture       = newCapture;
        _capturedHwnd  = item.Hwnd;

        var cap = _capture;
        _input = new Win32Input(
            regionProvider:    () => (cap.ScreenLeft, cap.ScreenTop, cap.Width, cap.Height),
            moveToClickDelayMs: _cfg.MoveToClickDelayMs,
            minClickHoldMs: _cfg.MinClickHoldMs,
            minKeyHoldMs: _cfg.MinKeyHoldMs,
            offsetX: _cfg.InputOffsetXPx,
            offsetY: _cfg.InputOffsetYPx);

        // Re-wire FlowRunner with the real Win32Input + gamepad
        _flowRunner = new FlowRunner(
            detector:         _detector!,
            input:            _input,
            gamepad:          _gamepad,
            ensureForeground: () => EnsureWindowForeground(_capturedHwnd),
            defaultPostTimeoutSeconds: _cfg.PostVerifyTimeoutSeconds,
            defaultPostFallbackSteps: _cfg.PostVerifyFallbackSteps,
            ocr:              _ocr);

        _flowRunner.OnStatusChanged += msg => Dispatcher.BeginInvoke(() =>
        {
            ReplayStatusLabel.Text = msg;
            AppendReplayLog(msg);
        });

        // Re-create PipelineRunner with the new FlowRunner
        _pipelineRunner = new PipelineRunner(
            runner:             _flowRunner,
            recorder:           _flowRecorder!,
            detector:           _detector!,
            flowsDir:           _cfg.FlowsDir,
            globalTemplatesDir: _cfg.TemplatesDir);

        _pipelineRunner.OnStatusChanged += msg => Dispatcher.BeginInvoke(() =>
        {
            PipelineStatusLabel.Text = msg;
            AppendReplayLog(msg);
        });

        CaptureInfoLabel.Text = $"Capture: {_capture.Width} x {_capture.Height}";

        _captureCts  = new CancellationTokenSource();
        _captureTask = Task.Run(() => CaptureLoopAsync(_captureCts.Token));
    }

    // -- Capture loop --------------------------------------------------------------

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        var heartbeat = TimeSpan.FromSeconds(1.0 / Math.Max(1, _cfg.HeartbeatFps));

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Kill-key check
                if (Win32Input.IsKeyDown(_cfg.KillVKey))
                {
                    Dispatcher.Invoke(() => Close());
                    break;
                }

                if (_capture is null) { await Task.Delay(100, ct); continue; }

                bool got;
                try { got = _capture.TryCapture(timeoutMs: 50); }
                catch (DxCaptureAccessLostException)
                {
#pragma warning disable CS4014
                    Dispatcher.BeginInvoke(() =>
                        CaptureInfoLabel.Text = "Capture: DX session lost - re-select window");
#pragma warning restore CS4014
                    break;
                }

                if (!got)
                {
                    await Task.Delay(10, ct);
                    continue;
                }

                var bgra = _capture.GetLatestBgra();
                if (bgra is null) continue;

                Interlocked.Increment(ref _frameCount);

                // Feed latest JPEG to recorder only when actively recording (template crop)
                if (_flowRecorder?.IsRecording == true)
                {
                    var jpeg = _capture.GetLatestJpeg(_cfg.JpegQuality);
                    if (jpeg is not null)
                        _flowRecorder.UpdateLatestFrame(jpeg);
                }

                // Decode BGRA → BGR Mat once for this tick (no JPEG round-trip)
                using var frameMat = BgraToMat(bgra, _capture.Width, _capture.Height);
                if (frameMat.Empty()) continue;

                // Live template scoring (Templates tab, 2 Hz)
                if (_liveScoreEnabled && Environment.TickCount64 >= _nextScoreMs)
                {
                    foreach (var (name, score) in _detector!.ScoreAllRaw(frameMat))
                        _liveScores[name] = score;
                    _nextScoreMs = Environment.TickCount64 + 500;
                }

                // Priority: pipeline runner > single flow runner
                if (_pipelineRunner is not null && _pipelineRunner.IsRunning)
                {
                    await _pipelineRunner.TickAsync(frameMat, ct);
                    if (!_pipelineRunner.IsRunning)
#pragma warning disable CS4014
                        Dispatcher.BeginInvoke(() => OnPipelineCompleted());
#pragma warning restore CS4014
                }
                else if (_flowRunner is not null && _flowRunner.IsRunning)
                {
                    await _flowRunner.TickAsync(frameMat, ct);
                    if (!_flowRunner.IsRunning)
#pragma warning disable CS4014
                        Dispatcher.BeginInvoke(() => OnFlowCompleted());
#pragma warning restore CS4014
                }
                else
                {
                    // Idle: heartbeat cadence only
                    await Task.Delay(heartbeat, ct);
                }
            }
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Capture] Fatal: {ex.Message}");
        }
    }

    // -- Frame helpers -------------------------------------------------------------

    /// <summary>
    /// Converts a raw BGRA buffer (from ICapture.GetLatestBgra) to a 3-channel
    /// BGR Mat suitable for OpenCV template matching, without any JPEG round-trip.
    /// </summary>
    private static OpenCvSharp.Mat BgraToMat(byte[] bgra, int width, int height)
    {
        var mat4 = new OpenCvSharp.Mat(height, width, OpenCvSharp.MatType.CV_8UC4);
        Marshal.Copy(bgra, 0, mat4.Data, bgra.Length);
        var mat3 = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(mat4, mat3, OpenCvSharp.ColorConversionCodes.BGRA2BGR);
        mat4.Dispose();
        return mat3;
    }

    // -- Training: Record ----------------------------------------------------------

    private void StartRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = FlowNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name)) { RecordStatusLabel.Text = "Enter a flow name first."; return; }

        // Apply crop config from UI
        if (_flowRecorder is null) return;
        if (double.TryParse(CropWidthBox.Text, out var cw))  _flowRecorder.CropWidthRatio  = cw;
        if (double.TryParse(CropHeightBox.Text, out var ch)) _flowRecorder.CropHeightRatio = ch;

        // Capture current window info so the flow can auto-select it on replay
        var wi = WindowCombo.SelectedItem as WindowItem;
        string? wTitle = (wi is { Hwnd: not 0 }) ? wi.Title       : null;
        string? wProc  = (wi is { Hwnd: not 0 }) ? wi.ProcessName : null;

        _flowRecorder.StartRecording(name, wTitle, wProc);
        _recorder?.SetTeachMode(true);

        StartRecordBtn.IsEnabled = false;
        StopRecordBtn.IsEnabled  = true;
        RecordStatusLabel.Text   = "Recording... perform actions in the game.";
        SetMode("RECORDING", isIdle: false);
    }

    private void StopRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_flowRecorder is null) return;

        _recorder?.SetTeachMode(false);
        var flow = _flowRecorder.StopRecording();

        StartRecordBtn.IsEnabled = true;
        StopRecordBtn.IsEnabled  = false;

        RecordStatusLabel.Text = $"Saved '{flow.Name}' - {flow.ActionCount} actions, " +
                                 $"{flow.GeneratedTemplates.Count} templates";
        SetMode("IDLE", isIdle: true);
        RefreshFlowsListInternal();
    }

    // -- Training: Flow list -------------------------------------------------------

    private void RefreshFlowsList_Click(object sender, RoutedEventArgs e) =>
        RefreshFlowsListInternal();

    private void RefreshFlowsListInternal()
    {
        if (_flowRecorder is null) return;
        var flows = _flowRecorder.ListFlows();

        // Training tab list
        SavedFlowsList.Items.Clear();
        foreach (var f in flows)
            SavedFlowsList.Items.Add(f);

        // Editor flow selector
        EditorFlowCombo.Items.Clear();
        foreach (var f in flows)
            EditorFlowCombo.Items.Add(f);

        // Replay single-flow selector
        var replaySel = ReplayFlowCombo.SelectedItem as FlowInfo;
        ReplayFlowCombo.Items.Clear();
        foreach (var f in flows)
            ReplayFlowCombo.Items.Add(f);
        if (replaySel is not null)
        {
            foreach (FlowInfo fi in ReplayFlowCombo.Items)
                if (fi.Slug == replaySel.Slug) { ReplayFlowCombo.SelectedItem = fi; break; }
        }
        else if (ReplayFlowCombo.Items.Count > 0)
            ReplayFlowCombo.SelectedIndex = 0;

        // Pipeline flow selector
        var pipelineSel = PipelineAddFlowCombo.SelectedItem as FlowInfo;
        PipelineAddFlowCombo.Items.Clear();
        foreach (var f in flows)
            PipelineAddFlowCombo.Items.Add(f);
        if (pipelineSel is not null)
        {
            foreach (FlowInfo fi in PipelineAddFlowCombo.Items)
                if (fi.Slug == pipelineSel.Slug) { PipelineAddFlowCombo.SelectedItem = fi; break; }
        }
        else if (PipelineAddFlowCombo.Items.Count > 0)
            PipelineAddFlowCombo.SelectedIndex = 0;
    }

    private void LoadFlowToEditor_Click(object sender, RoutedEventArgs e)
    {
        if (SavedFlowsList.SelectedItem is not FlowInfo info) return;
        LoadFlowIntoEditor(info.Slug);
        MainTabControl.SelectedIndex = 2; // Editor tab
    }

    private void LoadFlowToReplay_Click(object sender, RoutedEventArgs e)
    {
        if (SavedFlowsList.SelectedItem is not FlowInfo info) return;
        foreach (FlowInfo fi in ReplayFlowCombo.Items)
        {
            if (fi.Slug == info.Slug)
            {
                ReplayFlowCombo.SelectedItem = fi;
                break;
            }
        }
        // Auto-select capture window stored in the flow
        var flow = _flowRecorder?.LoadFlow(info.Slug);
        if (flow is not null)
            TryAutoSelectWindow(flow.CaptureWindowTitle, flow.CaptureProcessName);
        SwitchToReplayTab();
    }

    private void SwitchToReplayTab()
    {
        MainTabControl.SelectedIndex = 3; // Capture=0, Training=1, Editor=2, Replay=3
    }

    private void DeleteFlow_Click(object sender, RoutedEventArgs e)
    {
        if (SavedFlowsList.SelectedItem is not FlowInfo info) return;
        var res = MessageBox.Show(
            $"Delete flow '{info.Name}' and its templates?",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;
        _flowRecorder?.DeleteFlow(info.Slug);
        RefreshFlowsListInternal();
    }

    // -- Editor --------------------------------------------------------------------

    private void LoadFlowIntoEditor(string slug)
    {
        if (_flowRecorder is null) return;
        var flow = _flowRecorder.LoadFlow(slug);
        if (flow is null) { StatusBar.Text = $"Cannot load flow '{slug}'"; return; }

        _suppressEditEvents = true;
        try
        {
            _editorSteps.Clear();
            foreach (var a in flow.Actions)
                _editorSteps.Add(a);

            _editorOriginalSlug = slug;
            _editorCurrentName  = flow.Name;
            _editorDirty        = false;
            EditorDirtyLabel.Text = "";

            // Select in combo
            foreach (FlowInfo item in EditorFlowCombo.Items)
                if (item.Slug == slug) { EditorFlowCombo.SelectedItem = item; break; }

            // Refresh template list
            RefreshEditMatchList();

            // Clear edit panel
            _currentEditStep = null;
            UpdateEditPanelVisibility(null);
        }
        finally { _suppressEditEvents = false; }

        StatusBar.Text = $"Loaded '{flow.Name}' - {flow.ActionCount} steps";
    }

    private void RefreshEditMatchList()
    {
        var current = EditMatch.Text;
        var currentPost = EditPostMatch.Text;
        EditMatch.Items.Clear();
        EditPostMatch.Items.Clear();
        foreach (var n in _detector?.TemplateNames ?? [])
        {
            EditMatch.Items.Add(n);
            EditPostMatch.Items.Add(n);
        }
        EditMatch.Text = current;
        EditPostMatch.Text = currentPost;
    }

    private void EditorFlowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditEvents) return;
        if (EditorFlowCombo.SelectedItem is not FlowInfo info) return;
        LoadFlowIntoEditor(info.Slug);
    }

    private void EditorLoadFlow_Click(object sender, RoutedEventArgs e)
    {
        if (EditorFlowCombo.SelectedItem is not FlowInfo info) return;
        LoadFlowIntoEditor(info.Slug);
    }

    private void EditorNewFlow_Click(object sender, RoutedEventArgs e)
    {
        _suppressEditEvents = true;
        try
        {
            _editorSteps.Clear();
            _editorOriginalSlug   = "";
            _editorCurrentName    = "new_flow";
            _editorDirty          = false;
            EditorDirtyLabel.Text = "";
            EditorFlowCombo.SelectedIndex = -1;
            _currentEditStep = null;
            UpdateEditPanelVisibility(null);
        }
        finally { _suppressEditEvents = false; }

        StatusBar.Text = "New flow - add steps then save";
    }

    private void EditorAddStep_Click(object sender, RoutedEventArgs e)
    {
        var actionType = EditorAddActionCombo.SelectedItem as string ?? "wait";
        var step = new FlowAction { Action = actionType };

        switch (actionType)
        {
            case "keypress":
            case "gamepad_button":
                step.Key = ""; step.Duration = 0.1;
                break;
            case "key_down":
            case "key_up":
                step.Key = "";
                break;
            case "wait":
                step.Duration = 1.0;
                break;
            case "click":
                step.X = 0.5; step.Y = 0.5; step.Duration = 0.05;
                break;
            case "click_match":
                step.Match = ""; step.ClickTarget = "recorded_click";
                step.X = 0.5; step.Y = 0.5;
                step.PostTimeout = _cfg.PostVerifyTimeoutSeconds;
                step.PostFallback = _cfg.PostVerifyFallbackSteps;
                break;
            case "wait_for_match":
                step.Match = ""; step.Timeout = 30.0;
                break;
            case "scroll":
                step.Dx = 3; step.X = 0.5; step.Y = 0.5;
                break;
            case "break_if_match":
                step.Match = "";
                break;
            case "log_ocr":
                step.OcrRegion = new OcrRegion { X = 0.0, Y = 0.0, W = 0.5, H = 0.08 };
                step.OcrLabel  = "region";
                break;
            case "break_if_ocr_match":
                step.OcrRegion  = new OcrRegion { X = 0.0, Y = 0.0, W = 0.5, H = 0.08 };
                step.OcrPattern = "";
                break;
            case "gamepad_axis":
                step.Key = "LX"; step.X = 0.0;
                break;
        }

        int idx = EditorStepsList.SelectedIndex;
        if (idx >= 0 && idx < _editorSteps.Count)
        {
            _editorSteps.Insert(idx + 1, step);
            EditorStepsList.SelectedIndex = idx + 1;
        }
        else
        {
            _editorSteps.Add(step);
            EditorStepsList.SelectedIndex = _editorSteps.Count - 1;
        }

        EditorStepsList.ScrollIntoView(EditorStepsList.SelectedItem);
        MarkEditorDirty();
    }

    private void EditorDeleteStep_Click(object sender, RoutedEventArgs e)
    {
        int idx = EditorStepsList.SelectedIndex;
        if (idx < 0 || idx >= _editorSteps.Count) return;
        _editorSteps.RemoveAt(idx);
        if (_editorSteps.Count > 0)
            EditorStepsList.SelectedIndex = Math.Min(idx, _editorSteps.Count - 1);
        MarkEditorDirty();
    }

    private void EditorMoveUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = EditorStepsList.SelectedIndex;
        if (idx <= 0) return;
        var item = _editorSteps[idx];
        _editorSteps.RemoveAt(idx);
        _editorSteps.Insert(idx - 1, item);
        EditorStepsList.SelectedIndex = idx - 1;
        MarkEditorDirty();
    }

    private void EditorMoveDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = EditorStepsList.SelectedIndex;
        if (idx < 0 || idx >= _editorSteps.Count - 1) return;
        var item = _editorSteps[idx];
        _editorSteps.RemoveAt(idx);
        _editorSteps.Insert(idx + 1, item);
        EditorStepsList.SelectedIndex = idx + 1;
        MarkEditorDirty();
    }

    private void EditorStepsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditEvents) return;
        if (EditorStepsList.SelectedItem is not FlowAction action)
        {
            _currentEditStep = null;
            UpdateEditPanelVisibility(null);
            return;
        }
        _currentEditStep = action;
        PopulateEditFields(action);
    }

    private void PopulateEditFields(FlowAction action)
    {
        _suppressEditEvents = true;
        try
        {
            EditActionCombo.SelectedItem = action.Action;
            EditKey.Text       = action.Key      ?? "";
            EditDuration.Text  = action.Duration?.ToString("F3") ?? "";
            EditX.Text         = action.X?.ToString("F4")        ?? "";
            EditY.Text         = action.Y?.ToString("F4")        ?? "";
            EditTimeout.Text   = action.Timeout?.ToString("F1")  ?? "";
            EditDx.Text        = action.Dx?.ToString()           ?? "";
            EditNegate.IsChecked = action.Negate == true;
            EditMatch.Text     = action.Match ?? "";
            EditPostMatch.Text = action.PostMatch ?? "";
            EditPostTimeout.Text  = action.PostTimeout?.ToString("F1") ?? "";
            EditPostFallback.Text = action.PostFallback?.ToString() ?? "";

            if (action.ClickTarget is not null)
                EditClickTarget.SelectedItem = action.ClickTarget;
            else
                EditClickTarget.SelectedIndex = 0;

            EditOcrX.Text       = action.OcrRegion?.X.ToString("F4") ?? "";
            EditOcrY.Text       = action.OcrRegion?.Y.ToString("F4") ?? "";
            EditOcrW.Text       = action.OcrRegion?.W.ToString("F4") ?? "";
            EditOcrH.Text       = action.OcrRegion?.H.ToString("F4") ?? "";
            EditOcrLabel.Text   = action.OcrLabel   ?? "";
            EditOcrPattern.Text = action.OcrPattern ?? "";

            UpdateEditPanelVisibility(action.Action);
        }
        finally { _suppressEditEvents = false; }
    }

    private void UpdateEditPanelVisibility(string? actionType)
    {
        EditKeyRow.Visibility         = Visibility.Collapsed;
        EditDurationRow.Visibility    = Visibility.Collapsed;
        EditMatchRow.Visibility       = Visibility.Collapsed;
        EditXYRow.Visibility          = Visibility.Collapsed;
        EditClickTargetRow.Visibility = Visibility.Collapsed;
        EditTimeoutRow.Visibility     = Visibility.Collapsed;
        EditPostMatchRow.Visibility   = Visibility.Collapsed;
        EditPostTimeoutRow.Visibility = Visibility.Collapsed;
        EditPostFallbackRow.Visibility = Visibility.Collapsed;
        EditDxRow.Visibility          = Visibility.Collapsed;
        EditNegateRow.Visibility      = Visibility.Collapsed;
        EditOcrPickRow.Visibility     = Visibility.Collapsed;
        EditOcrXYRow.Visibility       = Visibility.Collapsed;
        EditOcrWHRow.Visibility       = Visibility.Collapsed;
        EditOcrLabelRow.Visibility    = Visibility.Collapsed;
        EditOcrPatternRow.Visibility  = Visibility.Collapsed;

        switch (actionType)
        {
            case "keypress":
            case "gamepad_button":
                EditKeyRow.Visibility      = Visibility.Visible;
                EditDurationRow.Visibility = Visibility.Visible;
                break;
            case "key_down":
            case "key_up":
                EditKeyRow.Visibility = Visibility.Visible;
                break;
            case "wait":
                EditDurationRow.Visibility = Visibility.Visible;
                break;
            case "click":
                EditXYRow.Visibility       = Visibility.Visible;
                EditDurationRow.Visibility = Visibility.Visible;
                break;
            case "click_match":
                EditMatchRow.Visibility       = Visibility.Visible;
                EditXYRow.Visibility          = Visibility.Visible;
                EditClickTargetRow.Visibility = Visibility.Visible;
                EditPostMatchRow.Visibility   = Visibility.Visible;
                EditPostTimeoutRow.Visibility = Visibility.Visible;
                EditPostFallbackRow.Visibility = Visibility.Visible;
                break;
            case "wait_for_match":
                EditMatchRow.Visibility   = Visibility.Visible;
                EditTimeoutRow.Visibility = Visibility.Visible;
                break;
            case "scroll":
                EditXYRow.Visibility = Visibility.Visible;
                EditDxRow.Visibility = Visibility.Visible;
                break;
            case "break_if_match":
                EditMatchRow.Visibility  = Visibility.Visible;
                EditNegateRow.Visibility = Visibility.Visible;
                break;
            case "log_ocr":
                EditOcrPickRow.Visibility  = Visibility.Visible;
                EditOcrXYRow.Visibility    = Visibility.Visible;
                EditOcrWHRow.Visibility    = Visibility.Visible;
                EditOcrLabelRow.Visibility = Visibility.Visible;
                break;
            case "break_if_ocr_match":
                EditOcrPickRow.Visibility    = Visibility.Visible;
                EditOcrXYRow.Visibility      = Visibility.Visible;
                EditOcrWHRow.Visibility      = Visibility.Visible;
                EditOcrPatternRow.Visibility = Visibility.Visible;
                EditNegateRow.Visibility     = Visibility.Visible;
                break;
            case "gamepad_axis":
                EditKeyRow.Visibility = Visibility.Visible;
                EditXYRow.Visibility  = Visibility.Visible; // X = axis value
                break;
        }
    }

    private void EditActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditEvents || _currentEditStep is null) return;
        if (EditActionCombo.SelectedItem is not string newAction) return;
        _currentEditStep.Action = newAction;
        UpdateEditPanelVisibility(newAction);
        RefreshStepDisplay(_currentEditStep);
        MarkEditorDirty();
    }

    // Three overloads so XAML can bind TextChanged, SelectionChanged, and Checked/Unchecked
    // to the same logical handler name.
    private void EditField_Changed(object sender, TextChangedEventArgs e)       => UpdateCurrentStepFromFields();
    private void EditField_Changed(object sender, SelectionChangedEventArgs e)  => UpdateCurrentStepFromFields();
    private void EditField_Changed(object sender, RoutedEventArgs e)            => UpdateCurrentStepFromFields();

    private void UpdateCurrentStepFromFields()
    {
        if (_suppressEditEvents || _currentEditStep is null) return;

        _currentEditStep.Key      = string.IsNullOrEmpty(EditKey.Text) ? null : EditKey.Text;
        _currentEditStep.Duration = double.TryParse(EditDuration.Text, out var d)  ? d      : null;
        _currentEditStep.Timeout  = double.TryParse(EditTimeout.Text,  out var t)  ? t      : null;
        _currentEditStep.PostTimeout = double.TryParse(EditPostTimeout.Text, out var pt) ? pt : null;
        _currentEditStep.PostFallback = int.TryParse(EditPostFallback.Text, out var pf)
            ? Math.Max(0, pf)
            : null;
        _currentEditStep.Dx       = int.TryParse(EditDx.Text,          out var dx) ? dx     : null;
        _currentEditStep.Negate   = EditNegate.IsChecked == true ? true : null;
        _currentEditStep.ClickTarget = EditClickTarget.SelectedItem as string;
        _currentEditStep.PostMatch = string.IsNullOrWhiteSpace(EditPostMatch.Text) ? null : EditPostMatch.Text;

        if (double.TryParse(EditX.Text, out var x)) _currentEditStep.X = x;
        if (double.TryParse(EditY.Text, out var y)) _currentEditStep.Y = y;

        // OCR region
        bool hasOcrX = double.TryParse(EditOcrX.Text, out var ox);
        bool hasOcrY = double.TryParse(EditOcrY.Text, out var oy);
        bool hasOcrW = double.TryParse(EditOcrW.Text, out var ow);
        bool hasOcrH = double.TryParse(EditOcrH.Text, out var oh);
        if (hasOcrX || hasOcrY || hasOcrW || hasOcrH)
        {
            var r = _currentEditStep.OcrRegion ?? new OcrRegion();
            if (hasOcrX) r.X = ox;
            if (hasOcrY) r.Y = oy;
            if (hasOcrW) r.W = ow;
            if (hasOcrH) r.H = oh;
            _currentEditStep.OcrRegion = r;
        }
        _currentEditStep.OcrLabel   = string.IsNullOrWhiteSpace(EditOcrLabel.Text)   ? null : EditOcrLabel.Text;
        _currentEditStep.OcrPattern = string.IsNullOrWhiteSpace(EditOcrPattern.Text) ? null : EditOcrPattern.Text;

        RefreshStepDisplay(_currentEditStep);
        MarkEditorDirty();
    }

    private void EditMatchCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditEvents || _currentEditStep is null) return;
        if (EditMatch.SelectedItem is string matchName && !string.IsNullOrEmpty(matchName))
        {
            _currentEditStep.Match = matchName;
            RefreshStepDisplay(_currentEditStep);
            MarkEditorDirty();
        }
    }

    private void EditMatchText_Changed(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_suppressEditEvents || _currentEditStep is null) return;
        _currentEditStep.Match = EditMatch.Text;
        RefreshStepDisplay(_currentEditStep);
        MarkEditorDirty();
    }

    private void EditPostMatchCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditEvents || _currentEditStep is null) return;
        if (EditPostMatch.SelectedItem is string matchName && !string.IsNullOrEmpty(matchName))
        {
            _currentEditStep.PostMatch = matchName;
            RefreshStepDisplay(_currentEditStep);
            MarkEditorDirty();
        }
    }

    private void EditPostMatchText_Changed(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_suppressEditEvents || _currentEditStep is null) return;
        _currentEditStep.PostMatch = string.IsNullOrWhiteSpace(EditPostMatch.Text) ? null : EditPostMatch.Text;
        RefreshStepDisplay(_currentEditStep);
        MarkEditorDirty();
    }

    private void EditOcrPickRegion_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEditStep is null) return;

        if (_capture is null)
        {
            MessageBox.Show("Capture is not running. Start a capture first.",
                "OCR region picker", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        byte[]? jpeg;
        try
        {
            _capture.TryCapture(timeoutMs: 50);
            jpeg = _capture.GetLatestJpeg(_cfg.JpegQuality);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not grab frame: {ex.Message}",
                "OCR region picker", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (jpeg is null)
        {
            MessageBox.Show("No frame available yet.",
                "OCR region picker", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var picker = new OcrRegionPickerWindow(jpeg) { Owner = this };
        if (picker.ShowDialog() != true || picker.SelectedRegion is null) return;

        var r = picker.SelectedRegion;
        _suppressEditEvents = true;
        try
        {
            EditOcrX.Text = r.X.ToString("F4");
            EditOcrY.Text = r.Y.ToString("F4");
            EditOcrW.Text = r.W.ToString("F4");
            EditOcrH.Text = r.H.ToString("F4");
        }
        finally { _suppressEditEvents = false; }

        _currentEditStep.OcrRegion = r;
        RefreshStepDisplay(_currentEditStep);
        MarkEditorDirty();
    }

    private async void EditOcrTest_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEditStep?.OcrRegion is not OcrRegion r) return;

        if (_ocr is null)
        {
            MessageBox.Show("OCR engine is not available on this system.",
                "Test OCR", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_capture is null)
        {
            MessageBox.Show("Capture is not running. Start a capture first.",
                "Test OCR", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        byte[]? bgra;
        int w, h;
        try
        {
            _capture.TryCapture(timeoutMs: 50);
            bgra = _capture.GetLatestBgra();
            w    = _capture.Width;
            h    = _capture.Height;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not grab frame: {ex.Message}",
                "Test OCR", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (bgra is null)
        {
            MessageBox.Show("No frame available yet.",
                "Test OCR", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string text;
        int px, py, pw, ph;
        using (var frame = BgraToMat(bgra, w, h))
        {
            px = (int)(r.X * frame.Cols);
            py = (int)(r.Y * frame.Rows);
            pw = (int)(r.W * frame.Cols);
            ph = (int)(r.H * frame.Rows);
            text = await _ocr.ReadRegionAsync(frame, r.X, r.Y, r.W, r.H);
        }

        MessageBox.Show(
            $"Region: ({px}, {py})  {pw}×{ph} px\n" +
            $"Frame:  {w}×{h} px\n\n" +
            $"Text read:\n\"{text}\"",
            "Test OCR result",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void RefreshStepDisplay(FlowAction action)
    {
        int idx = _editorSteps.IndexOf(action);
        if (idx < 0) return;
        bool prev = _suppressEditEvents;
        _suppressEditEvents = true;
        _editorSteps.RemoveAt(idx);
        _editorSteps.Insert(idx, action);
        EditorStepsList.SelectedIndex = idx;
        _suppressEditEvents = prev;
    }

    private void MarkEditorDirty()
    {
        _editorDirty = true;
        EditorDirtyLabel.Text = "? unsaved";
    }

    private void EditorSave_Click(object sender, RoutedEventArgs e)
    {
        if (_flowRecorder is null) return;

        var name = string.IsNullOrWhiteSpace(_editorCurrentName) ? "unnamed_flow" : _editorCurrentName;
        var slug = string.IsNullOrEmpty(_editorOriginalSlug)
            ? System.Text.RegularExpressions.Regex.Replace(
                name.ToLowerInvariant().Trim(), @"[^a-z0-9]+", "_").Trim('_')
            : _editorOriginalSlug;

        var flow = new Flow
        {
            Name        = name,
            Slug        = slug,
            Version     = 1,
            SavedAt     = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            Actions     = _editorSteps.ToList(),
            ActionCount = _editorSteps.Count,
        };

        _flowRecorder.SaveFlow(flow);

        _editorOriginalSlug   = slug;
        _editorDirty          = false;
        EditorDirtyLabel.Text = "";

        RefreshFlowsListInternal();
        StatusBar.Text = $"Saved '{name}' - {flow.ActionCount} steps";
    }

    private void EditorRevert_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_editorOriginalSlug))
        {
            _editorSteps.Clear();
            _editorDirty = false;
            EditorDirtyLabel.Text = "";
            return;
        }
        LoadFlowIntoEditor(_editorOriginalSlug);
    }

    // -- Pipeline ------------------------------------------------------------------

    private void PipelineRefresh_Click(object sender, RoutedEventArgs e) =>
        RefreshPipelineLoadCombo();

    private void RefreshPipelineLoadCombo()
    {
        var sel = PipelineLoadCombo.SelectedItem as PipelineInfo;
        PipelineLoadCombo.Items.Clear();
        foreach (var p in PipelineModel.List(_cfg.PipelinesDir))
            PipelineLoadCombo.Items.Add(p);
        if (sel is not null)
        {
            foreach (PipelineInfo pi in PipelineLoadCombo.Items)
                if (pi.Slug == sel.Slug) { PipelineLoadCombo.SelectedItem = pi; break; }
        }
        else if (PipelineLoadCombo.Items.Count > 0)
            PipelineLoadCombo.SelectedIndex = 0;
    }

    private void PipelineSave_Click(object sender, RoutedEventArgs e)
    {
        var name = PipelineNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name)) { PipelineStatusLabel.Text = "Enter a pipeline name first."; return; }
        if (_pipelineSteps.Count == 0)  { PipelineStatusLabel.Text = "Add steps before saving."; return; }

        var wi    = WindowCombo.SelectedItem as WindowItem;
        var model = new PipelineModel
        {
            Name                = name,
            Slug                = PipelineModel.Slugify(name),
            Version             = 1,
            SavedAt             = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            Loop                = PipelineLoopCheck.IsChecked == true,
            Steps               = _pipelineSteps.ToList(),
            CaptureWindowTitle  = (wi is { Hwnd: not 0 }) ? wi.Title       : null,
            CaptureProcessName  = (wi is { Hwnd: not 0 }) ? wi.ProcessName : null,
        };

        PipelineModel.Save(model, _cfg.PipelinesDir);
        RefreshPipelineLoadCombo();
        StatusBar.Text = $"Pipeline '{name}' saved — {model.Steps.Count} steps";
    }

    private void PipelineLoadCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PipelineLoadCombo.SelectedItem is not PipelineInfo info) return;
        LoadPipeline(info);
    }

    private void PipelineLoad_Click(object sender, RoutedEventArgs e)
    {
        if (PipelineLoadCombo.SelectedItem is not PipelineInfo info) return;
        LoadPipeline(info);
    }

    private void LoadPipeline(PipelineInfo info)
    {
        var model = PipelineModel.Load(info.Slug, _cfg.PipelinesDir);
        if (model is null) { PipelineStatusLabel.Text = "Failed to load pipeline."; return; }

        _pipelineSteps.Clear();
        foreach (var step in model.Steps)
            _pipelineSteps.Add(step);

        PipelineNameBox.Text        = model.Name;
        PipelineLoopCheck.IsChecked = model.Loop;

        TryAutoSelectWindow(model.CaptureWindowTitle, model.CaptureProcessName);
        PipelineStatusLabel.Text = $"Loaded '{model.Name}' — {model.Steps.Count} steps";
    }

    private void TryAutoSelectWindow(string? windowTitle, string? processName)
    {
        if (string.IsNullOrEmpty(windowTitle) && string.IsNullOrEmpty(processName)) return;
        foreach (WindowItem item in WindowCombo.Items)
        {
            if (!string.IsNullOrEmpty(windowTitle) &&
                item.Title.Contains(windowTitle, StringComparison.OrdinalIgnoreCase))
            { WindowCombo.SelectedItem = item; return; }

            if (!string.IsNullOrEmpty(processName) &&
                item.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
            { WindowCombo.SelectedItem = item; return; }
        }
    }

    private void PipelineAddStep_Click(object sender, RoutedEventArgs e)
    {
        if (PipelineAddFlowCombo.SelectedItem is not FlowInfo info) return;
        if (!int.TryParse(PipelineRepeatBox.Text, out int repeat) || repeat < 1) repeat = 1;
        _pipelineSteps.Add(new PipelineStep
        {
            FlowSlug = info.Slug,
            FlowName = info.Name,
            Repeat   = repeat,
        });
    }

    private void PipelineRemoveStep_Click(object sender, RoutedEventArgs e)
    {
        int idx = PipelineStepsList.SelectedIndex;
        if (idx < 0) return;
        _pipelineSteps.RemoveAt(idx);
    }

    private void PipelineMoveUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = PipelineStepsList.SelectedIndex;
        if (idx <= 0) return;
        var item = _pipelineSteps[idx];
        _pipelineSteps.RemoveAt(idx);
        _pipelineSteps.Insert(idx - 1, item);
        PipelineStepsList.SelectedIndex = idx - 1;
    }

    private void PipelineMoveDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = PipelineStepsList.SelectedIndex;
        if (idx < 0 || idx >= _pipelineSteps.Count - 1) return;
        var item = _pipelineSteps[idx];
        _pipelineSteps.RemoveAt(idx);
        _pipelineSteps.Insert(idx + 1, item);
        PipelineStepsList.SelectedIndex = idx + 1;
    }

    private void PipelineClear_Click(object sender, RoutedEventArgs e) =>
        _pipelineSteps.Clear();

    private void PipelineStart_Click(object sender, RoutedEventArgs e)
    {
        if (_pipelineRunner is null || _pipelineSteps.Count == 0)
        {
            PipelineStatusLabel.Text = "Add pipeline steps first.";
            return;
        }

        bool loop    = PipelineLoopCheck.IsChecked == true;
        bool started = _pipelineRunner.Start(_pipelineSteps, loop);
        if (!started)
        {
            PipelineStatusLabel.Text = "Failed to start - check flow names.";
            return;
        }

        PipelineStartBtn.IsEnabled = false;
        PipelineStopBtn.IsEnabled  = true;
        PipelineStatusLabel.Text   = "Pipeline running...";
        SetMode("REPLAYING", isIdle: false);
    }

    private void PipelineStop_Click(object sender, RoutedEventArgs e)
    {
        _pipelineRunner?.Stop();
        OnPipelineCompleted();
    }

    private void OnPipelineCompleted()
    {
        PipelineStartBtn.IsEnabled = true;
        PipelineStopBtn.IsEnabled  = false;
        SetMode("IDLE", isIdle: true);
    }

    // -- Replay --------------------------------------------------------------------

    private void ReplayRefresh_Click(object sender, RoutedEventArgs e) =>
        RefreshFlowsListInternal();

    private void ReplayStart_Click(object sender, RoutedEventArgs e)
    {
        if (ReplayFlowCombo.SelectedItem is not FlowInfo info) return;
        if (_flowRecorder is null || _flowRunner is null) return;

        var flow = _flowRecorder.LoadFlow(info.Slug);
        if (flow is null) { ReplayStatusLabel.Text = "Failed to load flow."; return; }

        // Load templates for this flow
        _detector!.UnloadAll();
        if (Directory.Exists(_cfg.TemplatesDir))
            _detector.LoadDirectory(_cfg.TemplatesDir);
        var flowTemplateDir = Path.Combine(_cfg.FlowsDir, info.Slug);
        if (Directory.Exists(flowTemplateDir))
            _detector.LoadDirectory(flowTemplateDir);

        // Auto-select capture window stored in the flow
        TryAutoSelectWindow(flow.CaptureWindowTitle, flow.CaptureProcessName);

        bool loop = ReplayLoopCheck.IsChecked == true;
        _flowRunner.Start(flow, loop);

        RebuildTemplateScores();
        ReplayStartBtn.IsEnabled = false;
        ReplayStopBtn.IsEnabled  = true;
        ReplayStatusLabel.Text   = $"Running '{flow.Name}'";
        SetMode("REPLAYING", isIdle: false);
    }

    private void ReplayStop_Click(object sender, RoutedEventArgs e)
    {
        _flowRunner?.Stop();
        OnFlowCompleted();
    }

    private void OnFlowCompleted()
    {
        ReplayStartBtn.IsEnabled = true;
        ReplayStopBtn.IsEnabled  = false;
        SetMode("IDLE", isIdle: true);
    }

    private void ReloadTemplates_Click(object sender, RoutedEventArgs e)
    {
        _detector?.UnloadAll();
        if (Directory.Exists(_cfg.TemplatesDir))
            _detector?.LoadDirectory(_cfg.TemplatesDir);

        if (ReplayFlowCombo.SelectedItem is FlowInfo info)
        {
            var flowDir = Path.Combine(_cfg.FlowsDir, info.Slug);
            if (Directory.Exists(flowDir))
                _detector?.LoadDirectory(flowDir);
        }
        StatusBar.Text = $"Templates reloaded - {_detector?.TemplateNames.Count ?? 0} loaded";
        RebuildTemplateScores();
    }

    // -- Input recorder -> log + flow recorder -------------------------------------

    private void OnRecorderInput(UserInputEvent evt)
    {
        // Forward to flow recorder if recording
        if (_recorder?.IsTeachMode == true)
            _flowRecorder?.RecordEvent(evt);

        string line = evt.Action switch
        {
            "click"              => $"{Ts()}  click {evt.Button}  ({evt.X:F3}, {evt.Y:F3})  {evt.Duration:F2}s",
            "keypress"           => $"{Ts()}  key {evt.Key}  {evt.Duration:F2}s",
            "scroll"             => $"{Ts()}  scroll dx={evt.Dx}  ({evt.X:F3}, {evt.Y:F3})",
            "gamepad_button"     => $"{Ts()}  gamepad {evt.Key}  {evt.Duration:F2}s",
            "gamepad_button_down"=> $"{Ts()}  gamepad {evt.Key} down",
            "gamepad_button_up"  => $"{Ts()}  gamepad {evt.Key} up",
            "gamepad_axis"       => $"{Ts()}  axis {evt.Key} = {evt.X:F3}",
            _                    => $"{Ts()}  {evt.Action}",
        };

        if (_recorder?.IsTeachMode == true && _flowRecorder is not null)
        {
            Dispatcher.BeginInvoke(() =>
                RecordStatusLabel.Text = $"Recording... {_flowRecorder.ActionCount} actions captured");
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (LogBox.Items.Count >= 200) LogBox.Items.RemoveAt(0);
            LogBox.Items.Add(line);
            if (LogBox.Items.Count > 0)
                LogBox.ScrollIntoView(LogBox.Items[LogBox.Items.Count - 1]);
        });
    }

    // -- Replay log ----------------------------------------------------------------

    private void AppendReplayLog(string msg)
    {
        if (ReplayLogBox.Items.Count >= 200) ReplayLogBox.Items.RemoveAt(0);
        ReplayLogBox.Items.Add($"{Ts()}  {msg}");
        if (ReplayLogBox.Items.Count > 0)
            ReplayLogBox.ScrollIntoView(ReplayLogBox.Items[ReplayLogBox.Items.Count - 1]);
    }

    // -- Templates tab -------------------------------------------------------------

    private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ignore bubbled events from inner controls (ListBox, ComboBox, etc.)
        if (e.OriginalSource is not TabControl) return;

        bool isTemplatesTab = MainTabControl.SelectedIndex == 4;
        if (isTemplatesTab) RebuildTemplateScores();
        _liveScoreEnabled = isTemplatesTab && TemplateAutoRefreshCheck.IsChecked == true;
    }

    private void RebuildTemplateScores()
    {
        if (_detector is null) return;

        var items = _detector.TemplateNames
            .Select(n => new TemplateScoreItem(n, _detector.GetThreshold(n)))
            .OrderBy(i => i.FlowSlug)
            .ThenBy(i => i.Name)
            .ToList();

        _templateScores.Clear();
        foreach (var item in items)
        {
            if (_liveScores.TryGetValue(item.Name, out var cached))
                item.Score = cached;
            _templateScores.Add(item);
        }
    }

    private void TemplateAutoRefresh_Changed(object sender, RoutedEventArgs e)
    {
        _liveScoreEnabled = MainTabControl.SelectedIndex == 4
                            && TemplateAutoRefreshCheck.IsChecked == true;
    }

    private void TemplateRefresh_Click(object sender, RoutedEventArgs e)
    {
        RebuildTemplateScores();
        _nextScoreMs = 0; // force score on next capture tick
    }

    private void TemplateCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_detector is null || _capture is null)
        {
            StatusBar.Text = "Capture not ready";
            return;
        }

        byte[]? jpeg;
        try
        {
            _capture.TryCapture(timeoutMs: 50);
            jpeg = _capture.GetLatestJpeg(_cfg.JpegQuality);
        }
        catch (Exception ex)
        {
            StatusBar.Text = $"Capture failed: {ex.Message}";
            return;
        }

        if (jpeg is null)
        {
            StatusBar.Text = "No frame available yet";
            return;
        }

        try
        {
            var picker = new TemplateCaptureWindow(jpeg) { Owner = this };
            if (picker.ShowDialog() != true)
                return;

            using var crop = picker.TakeCroppedTemplate();
            if (crop is null || crop.Empty())
            {
                StatusBar.Text = "Template capture canceled";
                return;
            }

            var safeName = SanitizeTemplateName(picker.TemplateName);
            if (string.IsNullOrWhiteSpace(safeName))
                safeName = $"custom_{DateTime.Now:yyyyMMdd_HHmmss}";

            Directory.CreateDirectory(_cfg.TemplatesDir);
            var filePath = Path.Combine(_cfg.TemplatesDir, $"{safeName}.png");

            if (File.Exists(filePath))
            {
                var overwrite = MessageBox.Show(
                    $"Template '{safeName}' already exists. Overwrite?",
                    "Overwrite template",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (overwrite != MessageBoxResult.Yes)
                    return;
            }

            OpenCvSharp.Cv2.ImWrite(filePath, crop);
            _detector.LoadTemplate(filePath);

            RefreshEditMatchList();
            RebuildTemplateScores();
            _nextScoreMs = 0;
            StatusBar.Text = $"Template saved: {safeName}.png";
        }
        catch (Exception ex)
        {
            StatusBar.Text = $"Template capture failed: {ex.Message}";
        }
    }

    private static string SanitizeTemplateName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        return System.Text.RegularExpressions.Regex
            .Replace(value.Trim().ToLowerInvariant(), @"[^a-z0-9_-]+", "_")
            .Trim('_');
    }

    private void TemplateSaveThresholds_Click(object sender, RoutedEventArgs e)
    {
        _detector?.SaveThresholds();
        StatusBar.Text = "Thresholds saved";
    }

    private void ThresholdBox_LostFocus(object sender, RoutedEventArgs e) =>
        ApplyThresholdBox(sender as System.Windows.Controls.TextBox);

    private void ThresholdBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Return)
            (sender as System.Windows.Controls.TextBox)?.MoveFocus(
                new System.Windows.Input.TraversalRequest(
                    System.Windows.Input.FocusNavigationDirection.Next));
    }

    private void ApplyThresholdBox(System.Windows.Controls.TextBox? box)
    {
        if (box?.DataContext is not TemplateScoreItem item) return;
        if (!double.TryParse(box.Text,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var val))
        {
            box.Text = item.ThresholdText; // revert invalid input
            return;
        }
        item.Threshold = val;
        _detector?.SetThreshold(item.Name, val);
        _detector?.SaveThresholds();
        StatusBar.Text = "Threshold saved";
    }

    // -- UI helpers ----------------------------------------------------------------

    private void SetMode(string label, bool isIdle)
    {
        ModeLabel.Text = $"* {label}";
        if (isIdle)
        {
            ModeBadge.Background = new SolidColorBrush(Color.FromRgb(13, 26, 13));
            ModeBadge.BorderBrush = FindResource("Green") as Brush;
            ModeLabel.Foreground  = FindResource("Green") as Brush;
        }
        else if (label == "RECORDING")
        {
            ModeBadge.Background  = new SolidColorBrush(Color.FromRgb(45, 32, 0));
            ModeBadge.BorderBrush = FindResource("Yellow") as Brush;
            ModeLabel.Foreground  = FindResource("Yellow") as Brush;
        }
        else // REPLAYING
        {
            ModeBadge.Background  = new SolidColorBrush(Color.FromRgb(13, 26, 45));
            ModeBadge.BorderBrush = FindResource("Accent") as Brush;
            ModeLabel.Foreground  = FindResource("Accent") as Brush;
        }
    }

    private CaptureRegion GetCurrentRegion()
    {
        if (_capture is null) return new CaptureRegion(0, 0, 0, 0);
        return new CaptureRegion(_capture.ScreenLeft, _capture.ScreenTop, _capture.Width, _capture.Height);
    }

    private void UpdateXInputLabel()
    {
        var slots = new System.Text.StringBuilder();
        for (int i = 0; i < 4; i++)
            if (XInputGamepad.TryGetState(i, out _))
                slots.Append(slots.Length == 0 ? $"slot {i}" : $", {i}");
        XInputLabel.Text = slots.Length > 0
            ? $"XInput: {slots} (connected)"
            : "XInput: no controller detected";
    }

    private static string Ts() => DateTime.Now.ToString("HH:mm:ss");

    // -- Timer callbacks -----------------------------------------------------------

    private void StatusTimer_Tick(object? s, EventArgs e)
    {
        FrameLabel.Text = Interlocked.Read(ref _frameCount).ToString();

        if (!_liveScoreEnabled) return;
        foreach (var item in _templateScores)
            if (_liveScores.TryGetValue(item.Name, out var score))
                item.Score = score;
    }

    private void FpsTimer_Tick(object? s, EventArgs e)
    {
        long now = Interlocked.Read(ref _frameCount);
        FpsLabel.Text = (now - _lastFpsFrames).ToString();
        _lastFpsFrames = now;
    }

    // -- Button handlers -----------------------------------------------------------

    private void RefreshWindowList_Click(object sender, RoutedEventArgs e)
    {
        RefreshWindowList();
        UpdateXInputLabel();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) =>
        LogBox.Items.Clear();

    private void ClearReplayLog_Click(object sender, RoutedEventArgs e) =>
        ReplayLogBox.Items.Clear();

    private void InputToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_recorder is null) return;
        _recorder.EnableKeyboard = CbKeyboard.IsChecked == true;
        _recorder.EnableMouse    = CbMouse.IsChecked    == true;
        _recorder.EnableGamepad  = CbGamepad.IsChecked  == true;
    }

    // -- Window focus helpers ------------------------------------------------------

    private static void EnsureWindowForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || GetForegroundWindow() == hwnd) return;
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint myThread = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != myThread && AttachThreadInput(fgThread, myThread, true);
        try
        {
            for (int i = 0; i < 3 && GetForegroundWindow() != hwnd; i++)
            {
                SetForegroundWindow(hwnd);
                BringWindowToTop(hwnd);
                System.Threading.Thread.Sleep(30);
            }
        }
        finally
        {
            if (attached) AttachThreadInput(fgThread, myThread, false);
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool   SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool   BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint   GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool   AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    // -- Minimize to tray ----------------------------------------------------------

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState == WindowState.Minimized) Hide();
        base.OnStateChanged(e);
    }

    // -- Hotkeys ------------------------------------------------------------------

    private readonly ObservableCollection<HotkeyDef> _hotkeys = new();
    private volatile IReadOnlyList<HotkeyDef> _hotkeySnapshot = [];
    private Task _hotkeyPollTask = Task.CompletedTask;
    private bool _suppressHkEvents;
    private string _hotkeysPath = "hotkeys.json";

    private void InitHotkeys()
    {
        _hotkeysPath = Path.Combine(_cfg.FlowsDir.Split('/')[0], "hotkeys.json");

        // Populate key ComboBox
        foreach (var (code, name) in HotkeyDef.KeyNames)
            HkKeyCombo.Items.Add(new KeyItem(code, name));

        // Populate action ComboBox
        foreach (var a in HotkeyDef.ActionNames)
            HkActionCombo.Items.Add(a);

        HotkeyList.ItemsSource = _hotkeys;

        LoadHotkeys();
        _hotkeyPollTask = Task.Run(() => HotkeyPollLoopAsync(_appCts.Token));
    }

    private void LoadHotkeys()
    {
        _hotkeys.Clear();
        foreach (var hk in HotkeyDef.Load(_hotkeysPath))
            _hotkeys.Add(hk);
        _hotkeySnapshot = [.._hotkeys];
        RefreshHkPipelineCombo();
    }

    private void RefreshHkPipelineCombo()
    {
        var sel = HkPipelineCombo.SelectedItem as PipelineInfo;
        HkPipelineCombo.Items.Clear();
        foreach (var pi in PipelineModel.List(_cfg.PipelinesDir))
            HkPipelineCombo.Items.Add(pi);
        if (sel is not null)
            foreach (PipelineInfo item in HkPipelineCombo.Items)
                if (item.Slug == sel.Slug) { HkPipelineCombo.SelectedItem = item; break; }
    }

    private async Task HotkeyPollLoopAsync(CancellationToken ct)
    {
        var pressed = new HashSet<int>();
        while (!ct.IsCancellationRequested)
        {
            foreach (var hk in _hotkeySnapshot)
            {
                bool down = Win32Input.IsKeyDown(hk.KeyCode);
                if (down && pressed.Add(hk.KeyCode))
#pragma warning disable CS4014
                    Dispatcher.BeginInvoke(() => ExecuteHotkey(hk));
#pragma warning restore CS4014
                else if (!down)
                    pressed.Remove(hk.KeyCode);
            }
            await Task.Delay(50, ct);
        }
    }

    private void ExecuteHotkey(HotkeyDef hk)
    {
        switch (hk.Action)
        {
            case "start_pipeline":
                var pipeline = PipelineModel.Load(hk.PipelineSlug ?? "", _cfg.PipelinesDir);
                if (pipeline is null) { StatusBar.Text = $"[Hotkey] Pipeline '{hk.PipelineSlug}' not found"; return; }
                TryAutoSelectWindow(pipeline.CaptureWindowTitle, pipeline.CaptureProcessName);
                if (_pipelineRunner is null) return;
                _pipelineRunner.Start(pipeline.Steps, loop: hk.Loop);
                StatusBar.Text = $"[Hotkey] Started pipeline '{pipeline.Name}'";
                SwitchToReplayTab();
                break;

            case "stop_pipeline":
                _pipelineRunner?.Stop();
                StatusBar.Text = "[Hotkey] Pipeline stopped";
                break;

            case "stop_flow":
                _flowRunner?.Stop();
                StatusBar.Text = "[Hotkey] Flow stopped";
                break;

            case "stop_all":
                _pipelineRunner?.Stop();
                _flowRunner?.Stop();
                StatusBar.Text = "[Hotkey] Stopped";
                break;
        }
    }

    // UI handlers

    private void HotkeyList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HotkeyList.SelectedItem is not HotkeyDef hk)
        {
            HotkeyEditPanel.Visibility = Visibility.Collapsed;
            return;
        }
        HotkeyEditPanel.Visibility = Visibility.Visible;
        _suppressHkEvents = true;
        try
        {
            HkKeyCombo.SelectedItem = HkKeyCombo.Items.OfType<KeyItem>()
                .FirstOrDefault(k => k.Code == hk.KeyCode);
            HkActionCombo.SelectedItem = hk.Action;
            RefreshHkPipelineCombo();
            HkPipelineCombo.SelectedItem = HkPipelineCombo.Items.OfType<PipelineInfo>()
                .FirstOrDefault(p => p.Slug == hk.PipelineSlug);
            HkLoopCheck.IsChecked = hk.Loop;
            UpdateHkActionVisibility(hk.Action);
        }
        finally { _suppressHkEvents = false; }
    }

    private void HkActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressHkEvents) return;
        UpdateHkActionVisibility(HkActionCombo.SelectedItem as string);
    }

    private void HkField_Changed(object sender, RoutedEventArgs e) { /* apply on button */ }

    private void UpdateHkActionVisibility(string? action)
    {
        bool isPipeline = action == "start_pipeline";
        HkPipelineLabel.Visibility = isPipeline ? Visibility.Visible : Visibility.Collapsed;
        HkPipelineCombo.Visibility = isPipeline ? Visibility.Visible : Visibility.Collapsed;
        HkLoopLabel.Visibility     = isPipeline ? Visibility.Visible : Visibility.Collapsed;
        HkLoopCheck.Visibility     = isPipeline ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HotkeyApply_Click(object sender, RoutedEventArgs e)
    {
        if (HotkeyList.SelectedItem is not HotkeyDef hk) return;
        if (HkKeyCombo.SelectedItem is not KeyItem ki) return;

        hk.KeyCode      = ki.Code;
        hk.Action       = HkActionCombo.SelectedItem as string ?? "stop_all";
        hk.PipelineSlug = (HkPipelineCombo.SelectedItem as PipelineInfo)?.Slug;
        hk.Loop         = HkLoopCheck.IsChecked == true;

        // Refresh list display
        int idx = HotkeyList.SelectedIndex;
        _hotkeys[idx] = hk;
        HotkeyList.SelectedIndex = idx;
        _hotkeySnapshot = [.._hotkeys];
    }

    private void HotkeyAdd_Click(object sender, RoutedEventArgs e)
    {
        var hk = new HotkeyDef();
        _hotkeys.Add(hk);
        _hotkeySnapshot = [.._hotkeys];
        HotkeyList.SelectedItem = hk;
        HotkeyList.ScrollIntoView(hk);
    }

    private void HotkeyRemove_Click(object sender, RoutedEventArgs e)
    {
        if (HotkeyList.SelectedItem is not HotkeyDef hk) return;
        _hotkeys.Remove(hk);
        _hotkeySnapshot = [.._hotkeys];
        HotkeyEditPanel.Visibility = Visibility.Collapsed;
    }

    private void HotkeySave_Click(object sender, RoutedEventArgs e)
    {
        HotkeyDef.Save(_hotkeys, _hotkeysPath);
        StatusBar.Text = $"Hotkeys saved ({_hotkeys.Count})";
    }

    private record KeyItem(int Code, string Name)
    {
        public override string ToString() => Name;
    }

    // -- Cleanup -------------------------------------------------------------------

    private bool _reallyClosing;
    private bool _tearingDown;

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyClosing) { e.Cancel = true; Hide(); return; }
        if (_tearingDown) return;

        e.Cancel     = true;
        _tearingDown = true;

        _tray?.Dispose();
        _statusTimer.Stop();
        _fpsTimer.Stop();

        _pipelineRunner?.Stop();
        _flowRunner?.Stop();
        _recorder?.SetTeachMode(false);
        _detector?.SaveThresholds();

        await _appCts.CancelAsync();
        await _captureCts.CancelAsync();
        try { await _captureTask; } catch { }

        _recorder?.Dispose();
        _capture?.Dispose();
        _gamepad?.Dispose();
        _detector?.Dispose();

        _appCts.Dispose();
        _captureCts.Dispose();

        System.Windows.Application.Current.Shutdown();
    }

    internal void ExitApplication()
    {
        _reallyClosing = true;
        Close();
    }
}
