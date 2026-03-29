using AutoClicker.Agent.Detection;
using OpenCvSharp;
using System.IO;

namespace AutoClicker.Agent.Flows;

/// <summary>
/// Runs a list of PipelineSteps sequentially, repeating each flow N times.
/// Delegates actual frame-by-frame execution to a shared FlowRunner instance.
/// </summary>
public sealed class PipelineRunner
{
    private readonly FlowRunner       _runner;
    private readonly FlowRecorder     _recorder;
    private readonly TemplateDetector _detector;
    private readonly string           _flowsDir;
    private readonly string           _globalTemplatesDir;

    private List<PipelineStep> _steps = [];
    private int  _stepIndex;
    private int  _currentRepeat;
    private bool _loop;

    public bool   IsRunning { get; private set; }
    public string Status    { get; private set; } = "Idle";

    public event Action<string>? OnStatusChanged;

    public PipelineRunner(
        FlowRunner       runner,
        FlowRecorder     recorder,
        TemplateDetector detector,
        string           flowsDir,
        string           globalTemplatesDir)
    {
        _runner             = runner;
        _recorder           = recorder;
        _detector           = detector;
        _flowsDir           = flowsDir;
        _globalTemplatesDir = globalTemplatesDir;
    }

    // ── Control ──────────────────────────────────────────────────────────────────

    /// <returns>false if the step list is empty or the first flow cannot be loaded.</returns>
    public bool Start(IEnumerable<PipelineStep> steps, bool loop)
    {
        _steps         = steps.ToList();
        _stepIndex     = 0;
        _currentRepeat = 0;
        _loop          = loop;
        IsRunning      = true;

        if (_steps.Count == 0) { IsRunning = false; return false; }
        return LoadCurrentFlow();
    }

    public void Stop()
    {
        _runner.Stop();
        IsRunning = false;
        SetStatus("Stopped");
    }

    // ── Capture-loop tick ─────────────────────────────────────────────────────────

    public async Task TickAsync(Mat frame, CancellationToken ct)
    {
        if (!IsRunning) return;

        // If the inner runner finished, advance pipeline
        if (!_runner.IsRunning)
        {
            _currentRepeat++;

            if (_currentRepeat >= _steps[_stepIndex].Repeat)
            {
                _stepIndex++;
                _currentRepeat = 0;
            }

            if (_stepIndex >= _steps.Count)
            {
                if (_loop)
                {
                    _stepIndex     = 0;
                    _currentRepeat = 0;
                }
                else
                {
                    IsRunning = false;
                    SetStatus("Pipeline completed");
                    return;
                }
            }

            if (!LoadCurrentFlow())
            {
                IsRunning = false;
                return;
            }
        }

        await _runner.TickAsync(frame, ct);
    }

    // ── Internals ─────────────────────────────────────────────────────────────────

    private bool LoadCurrentFlow()
    {
        if (_stepIndex >= _steps.Count) return false;

        var step = _steps[_stepIndex];
        var flow = _recorder.LoadFlow(step.FlowSlug);
        if (flow is null)
        {
            SetStatus($"Flow '{step.FlowSlug}' not found — cannot continue");
            return false;
        }

        // Reload templates: global first, then flow-specific (may override)
        _detector.UnloadAll();
        if (Directory.Exists(_globalTemplatesDir))
            _detector.LoadDirectory(_globalTemplatesDir);
        var flowDir = Path.Combine(_flowsDir, step.FlowSlug);
        if (Directory.Exists(flowDir))
            _detector.LoadDirectory(flowDir);

        _runner.Start(flow, loop: false);

        SetStatus($"[{_stepIndex + 1}/{_steps.Count}] '{step.FlowName}'" +
                  $"  run {_currentRepeat + 1}/{step.Repeat}");
        return true;
    }

    private void SetStatus(string msg)
    {
        Status = msg;
        try { OnStatusChanged?.Invoke(msg); } catch { /* ignore */ }
    }
}
