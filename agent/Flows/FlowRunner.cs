using AutoClicker.Agent.Detection;
using AutoClicker.Agent.Input;
using OpenCvSharp;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AutoClicker.Agent.Flows;

/// <summary>
/// Replays a recorded flow sequentially. TickAsync is called from the capture loop.
/// </summary>
public sealed class FlowRunner
{
    private readonly TemplateDetector _detector;
    private readonly OcrDetector? _ocr;
    private readonly Win32Input _input;
    private readonly XInputGamepad? _gamepad;
    private readonly Action _ensureForeground;
    private readonly double _defaultPostTimeoutSeconds;
    private readonly int _defaultPostFallbackSteps;

    private Flow? _flow;
    private int _index;
    private bool _loop;

    // Timeout tracking for click_match / wait_for_match
    private readonly Stopwatch _matchSw = new();
    private double _matchTimeout;

    // Post-click verification state
    private bool _verifyingPost;
    private string? _postTemplate;
    private double _postTimeout;
    private int _postFallback;
    private readonly Stopwatch _postSw = new();

    public bool IsRunning { get; private set; }
    public string CurrentStatus { get; private set; } = "Idle";
    public Flow? ActiveFlow => _flow;
    public int StepIndex => _index;
    public int StepCount => _flow?.Actions.Count ?? 0;

    public event Action<string>? OnStatusChanged;

    public FlowRunner(
        TemplateDetector detector,
        Win32Input input,
        XInputGamepad? gamepad,
        Action ensureForeground,
        double defaultPostTimeoutSeconds = 5.0,
        int defaultPostFallbackSteps = 1,
        OcrDetector? ocr = null)
    {
        _detector = detector;
        _ocr = ocr;
        _input = input;
        _gamepad = gamepad;
        _ensureForeground = ensureForeground;
        _defaultPostTimeoutSeconds = Math.Max(0.1, defaultPostTimeoutSeconds);
        _defaultPostFallbackSteps = Math.Max(0, defaultPostFallbackSteps);
    }

    public void Start(Flow flow, bool loop)
    {
        _flow = flow;
        _index = 0;
        _loop = loop;
        _matchSw.Reset();
        ResetPostVerify();
        IsRunning = true;
        SetStatus($"Starting '{flow.Name}' ({flow.Actions.Count} steps)");
    }

    public void Stop()
    {
        IsRunning = false;
        _matchSw.Reset();
        ResetPostVerify();
        SetStatus("Stopped");
    }

    /// <summary>
    /// Process one tick for the current step. Call this from the capture loop.
    /// </summary>
    public async Task TickAsync(Mat frame, CancellationToken ct)
    {
        if (!IsRunning || _flow is null)
        {
            return;
        }

        // Handle post-click verification before advancing index.
        if (_verifyingPost)
        {
            TickPostVerify(frame);
            return;
        }

        if (_index >= _flow.Actions.Count)
        {
            // Clear any dangling match/verify state before starting the next pass.
            _matchSw.Reset();
            ResetPostVerify();

            if (_loop)
            {
                _index = 0;
                SetStatus($"Loop '{_flow.Name}'");
            }
            else
            {
                IsRunning = false;
                SetStatus($"Completed '{_flow.Name}'");
            }

            return;
        }

        var action = _flow.Actions[_index];
        SetStatus($"[{_index + 1}/{_flow.Actions.Count}] {action.Action}" +
                  (action.Match is not null ? $" ({action.Match})" : "") +
                  (action.Key is not null ? $" {action.Key}" : ""));

        try
        {
            await ExecuteStepAsync(action, frame, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            IsRunning = false;
        }
        catch (Exception ex)
        {
            SetStatus($"Error at step {_index + 1}: {ex.Message}");
            // Brief back-off so the error is visible before retrying.
            await Task.Delay(500, ct);
        }
    }

    private async Task ExecuteStepAsync(FlowAction action, Mat frame, CancellationToken ct)
    {
        switch (action.Action)
        {
            case "wait":
                await Task.Delay(TimeSpan.FromSeconds(action.Duration ?? 0.1), ct);
                Advance();
                break;

            case "keypress":
                _ensureForeground();
                _input.KeyPress(action.Key!, action.Duration ?? 0.05);
                Advance();
                break;

            case "key_down":
                _ensureForeground();
                _input.KeyDown(action.Key!);
                Advance();
                break;

            case "key_up":
                _ensureForeground();
                _input.KeyUp(action.Key!);
                Advance();
                break;

            case "click":
                _ensureForeground();
                _input.Click(
                    action.X ?? 0.5,
                    action.Y ?? 0.5,
                    action.Button ?? "left",
                    action.Duration ?? 0.05);
                Advance();
                break;

            case "scroll":
                _ensureForeground();
                _input.Scroll(action.X ?? 0.5, action.Y ?? 0.5, action.Dx ?? 0);
                Advance();
                break;

            case "click_match":
            {
                if (!_matchSw.IsRunning)
                {
                    _matchSw.Restart();
                    _matchTimeout = action.Timeout ?? 15.0;
                }

                if (frame.Empty()) break;

                var match = (action.X.HasValue && action.Y.HasValue)
                    ? _detector.DetectOneNear(frame, action.Match!, action.X.Value, action.Y.Value)
                    : _detector.DetectOne(frame, action.Match!);
                if (match is not null)
                {
                    Log($"[match] '{action.Match}' score={match.Score:F2} in {_matchSw.ElapsedMilliseconds}ms");
                    _matchSw.Reset();
                    _ensureForeground();

                    double cx = action.ClickTarget == "match_center"
                        ? match.CenterX
                        : action.X ?? match.CenterX;
                    double cy = action.ClickTarget == "match_center"
                        ? match.CenterY
                        : action.Y ?? match.CenterY;

                    _input.Click(cx, cy, action.Button ?? "left", action.Duration ?? 0.05);

                    // Start post-click verification if configured.
                    if (!string.IsNullOrWhiteSpace(action.PostMatch))
                    {
                        _verifyingPost = true;
                        _postTemplate = action.PostMatch;
                        _postTimeout = action.PostTimeout ?? _defaultPostTimeoutSeconds;
                        _postFallback = Math.Max(0, action.PostFallback ?? _defaultPostFallbackSteps);
                        _postSw.Restart();
                    }
                    else
                    {
                        Advance();
                    }
                }
                else if (_matchSw.Elapsed.TotalSeconds > _matchTimeout)
                {
                    _matchSw.Reset();
                    HandleStepTimeout(
                        action,
                        $"Timeout on '{action.Match}' at step {_index + 1}");
                }

                break;
            }

            case "wait_for_match":
            {
                if (!_matchSw.IsRunning)
                {
                    _matchSw.Restart();
                    _matchTimeout = action.Timeout ?? 30.0;
                }

                if (frame.Empty()) break;

                var match = _detector.DetectOne(frame, action.Match!);
                if (match is not null)
                {
                    Log($"[match] '{action.Match}' score={match.Score:F2} in {_matchSw.ElapsedMilliseconds}ms");
                    _matchSw.Reset();
                    Advance();
                }
                else if (_matchSw.Elapsed.TotalSeconds > _matchTimeout)
                {
                    _matchSw.Reset();
                    HandleStepTimeout(
                        action,
                        $"Timeout on wait_for '{action.Match}' at step {_index + 1}");
                }

                break;
            }

            case "break_if_match":
            {
                if (frame.Empty()) break;

                bool found = _detector.DetectOne(frame, action.Match!) is not null;
                if (action.Negate == true)
                {
                    found = !found;
                }

                if (found)
                {
                    IsRunning = false;
                    SetStatus($"Break condition met at step {_index + 1}");
                    return;
                }

                Advance();
                break;
            }

            case "log_ocr":
            {
                if (_ocr is null || frame.Empty() || action.OcrRegion is null) { Advance(); break; }

                var r = action.OcrRegion;
                var text = await _ocr.ReadRegionAsync(frame, r.X, r.Y, r.W, r.H);
                int px = (int)(r.X * frame.Cols), py = (int)(r.Y * frame.Rows);
                int pw = (int)(r.W * frame.Cols), ph = (int)(r.H * frame.Rows);
                Log($"[ocr:{action.OcrLabel ?? "?"}] ({px},{py} {pw}x{ph}px) \"{text}\"");
                Advance();
                break;
            }

            case "break_if_ocr_match":
            {
                if (_ocr is null || frame.Empty() || action.OcrRegion is null) { Advance(); break; }

                var r = action.OcrRegion;
                var text = await _ocr.ReadRegionAsync(frame, r.X, r.Y, r.W, r.H);
                Log($"[ocr_check] \"{text}\"");

                bool found = action.OcrPattern is not null
                    && text.Contains(action.OcrPattern, StringComparison.OrdinalIgnoreCase);
                if (action.Negate == true) found = !found;

                if (found)
                {
                    IsRunning = false;
                    SetStatus($"OCR break at step {_index + 1}: \"{text}\"");
                    return;
                }

                Advance();
                break;
            }

            case "gamepad_button":
                _gamepad?.PressButton(action.Key!, action.Duration ?? 0.05);
                Advance();
                break;

            case "gamepad_button_down":
                _gamepad?.ButtonDown(action.Key!);
                Advance();
                break;

            case "gamepad_button_up":
                _gamepad?.ButtonUp(action.Key!);
                Advance();
                break;

            case "gamepad_axis":
                _gamepad?.SetAxis(action.Key!, action.X ?? 0);
                Advance();
                break;

            default:
                Advance();
                break;
        }
    }

    private void TickPostVerify(Mat frame)
    {
        if (_postTemplate is null)
        {
            ResetPostVerify();
            Advance();
            return;
        }

        bool found = _detector.DetectOne(frame, _postTemplate) is not null;
        if (found)
        {
            ResetPostVerify();
            Advance();
            return;
        }

        if (_postSw.Elapsed.TotalSeconds <= _postTimeout)
        {
            return;
        }

        string template = _postTemplate;
        int fallback = _postFallback;
        ResetPostVerify();

        if (fallback > 0)
        {
            Fallback(fallback, $"Post-check timeout on '{template}'");
            return;
        }

        SetStatus($"Post-check timeout on '{template}' - retrying step {_index + 1}");
    }

    private void HandleStepTimeout(FlowAction action, string label)
    {
        int fallback = Math.Max(0, action.PostFallback ?? 0);
        if (fallback > 0)
        {
            Fallback(fallback, label);
            return;
        }

        SetStatus($"{label} - retrying step {_index + 1}");
    }

    private void Fallback(int stepsBack, string reason)
    {
        int steps = Math.Max(0, stepsBack);
        _index = Math.Max(0, _index - steps);
        _matchSw.Reset();
        SetStatus($"{reason} - fallback to step {_index + 1}");
    }

    private void ResetPostVerify()
    {
        _verifyingPost = false;
        _postTemplate = null;
        _postTimeout = 0;
        _postFallback = 0;
        _postSw.Reset();
    }

    private void Advance()
    {
        _index++;
        _matchSw.Reset();
        ResetPostVerify();
    }

    private void SetStatus(string msg)
    {
        CurrentStatus = msg;
        try
        {
            OnStatusChanged?.Invoke(msg);
        }
        catch
        {
            // Ignore UI handler exceptions.
        }
    }

    /// <summary>Emits a log line without overwriting CurrentStatus.</summary>
    private void Log(string msg)
    {
        try { OnStatusChanged?.Invoke(msg); } catch { }
    }
}
