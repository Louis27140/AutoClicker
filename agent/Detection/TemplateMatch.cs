namespace AutoClicker.Agent.Detection;

/// <summary>
/// Result of a single template match against a frame.
/// All coordinates are normalised [0.0–1.0] relative to the frame dimensions.
/// </summary>
public sealed record TemplateMatch(
    string Name,
    float  Score,
    double X,
    double Y,
    double W,
    double H)
{
    public double CenterX => X + W / 2.0;
    public double CenterY => Y + H / 2.0;
}
