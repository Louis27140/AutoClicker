using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace AutoClicker.Agent.UI;

/// <summary>
/// One row in the live template-score monitor. Implements INPC so the ListBox
/// updates in real time when Score or Threshold changes.
/// </summary>
public sealed class TemplateScoreItem : INotifyPropertyChanged
{
    private float  _score;
    private double _threshold;

    public string Name     { get; }
    public string FlowSlug { get; }

    public float Score
    {
        get => _score;
        set
        {
            if (Math.Abs(_score - value) < 0.003f) return;
            _score = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMatching));
        }
    }

    public double Threshold
    {
        get => _threshold;
        set
        {
            _threshold = Math.Clamp(value, 0.0, 1.0);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThresholdText));
            OnPropertyChanged(nameof(IsMatching));
        }
    }

    public bool   IsMatching   => _score >= (float)_threshold;
    public string ThresholdText => _threshold.ToString("F2", CultureInfo.InvariantCulture);

    public TemplateScoreItem(string name, double threshold)
    {
        Name      = name;
        FlowSlug  = ExtractFlowSlug(name);
        _threshold = threshold;
    }

    /// <summary>
    /// Extracts the flow slug from a template name like "gather_001" → "gather".
    /// Names that don't match the pattern (global templates) return "(global)".
    /// </summary>
    private static string ExtractFlowSlug(string name)
    {
        var m = Regex.Match(name, @"^(.+)_\d{3}$");
        return m.Success ? m.Groups[1].Value : "(global)";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? p = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
