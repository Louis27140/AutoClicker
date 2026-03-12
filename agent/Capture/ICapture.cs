namespace AutoClicker.Agent.Capture;

/// <summary>
/// Common interface for all capture backends (full-monitor or window-specific).
/// </summary>
public interface ICapture : IDisposable
{
    int Width  { get; }
    int Height { get; }

    /// <summary>
    /// Pixel X of the capture origin in virtual-desktop coordinates.
    /// Used by Win32Input to map normalised [0,1] coords to absolute screen positions.
    /// DxCapture returns 0 (primary monitor assumed); WindowCapture returns the
    /// actual window left edge so clicks land inside the window.
    /// </summary>
    int ScreenLeft { get; }

    /// <summary>
    /// Pixel Y of the capture origin in virtual-desktop coordinates.
    /// </summary>
    int ScreenTop  { get; }

    /// <summary>
    /// Acquire the latest frame.
    /// Returns <c>true</c> when a new frame is available.
    /// Returns <c>false</c> on timeout / no new frame.
    /// </summary>
    bool TryCapture(int timeoutMs = 50);

    /// <summary>Returns the latest frame compressed to JPEG, or <c>null</c>.</summary>
    byte[]? GetLatestJpeg(int quality = 75);

    /// <summary>Returns raw BGRA bytes (width × height × 4), or <c>null</c>.</summary>
    byte[]? GetLatestBgra();
}
