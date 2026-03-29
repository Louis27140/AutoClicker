using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AutoClicker.Agent.Detection;

/// <summary>
/// Reads text from screen regions using the built-in Windows OCR engine.
/// All region coordinates are normalised [0.0–1.0] relative to the frame.
/// </summary>
public sealed class OcrDetector
{
    private readonly OcrEngine _engine;

    public OcrDetector()
    {
        _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                  ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"))
                  ?? throw new InvalidOperationException(
                      "No Windows OCR engine is available on this system.");
    }

    /// <summary>
    /// Reads all text found in the normalised region of <paramref name="frame"/>.
    /// Returns an empty string if the region is degenerate or the frame is empty.
    /// </summary>
    public async Task<string> ReadRegionAsync(
        Mat frame, double rx, double ry, double rw, double rh)
    {
        if (frame.Empty()) return "";

        int x = (int)Math.Clamp(rx * frame.Cols, 0, frame.Cols - 1);
        int y = (int)Math.Clamp(ry * frame.Rows, 0, frame.Rows - 1);
        int w = (int)Math.Clamp(rw * frame.Cols, 1, frame.Cols - x);
        int h = (int)Math.Clamp(rh * frame.Rows, 1, frame.Rows - y);

        using var roi  = new Mat(frame, new Rect(x, y, w, h));
        using var bgra = new Mat();
        Cv2.CvtColor(roi, bgra, ColorConversionCodes.BGR2BGRA);

        var pixels = new byte[bgra.Width * bgra.Height * 4];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);

        using var sb = SoftwareBitmap.CreateCopyFromBuffer(
            pixels.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            bgra.Width, bgra.Height,
            BitmapAlphaMode.Ignore);

        var result = await _engine.RecognizeAsync(sb);
        return result.Text ?? "";
    }
}
