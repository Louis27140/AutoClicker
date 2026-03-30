using AutoClicker.Agent.Flows;
using OpenCvSharp;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AutoClicker.Agent.UI;

public partial class OcrRegionPickerWindow : System.Windows.Window
{
    private readonly Mat _frame;
    private System.Windows.Rect _selection;
    private bool _hasSelection;
    private bool _uiReady;
    private bool _dragging;
    private System.Windows.Point _dragStart;
    private double _zoom = 1.0;
    private bool _suppressZoomChange;

    /// <summary>Normalised [0,1] region set after DialogResult = true.</summary>
    public OcrRegion? SelectedRegion { get; private set; }

    public OcrRegionPickerWindow(byte[] jpegFrame)
    {
        InitializeComponent();

        _frame = Cv2.ImDecode(jpegFrame, ImreadModes.Color);
        if (_frame.Empty())
            throw new InvalidOperationException("Failed to decode capture frame.");

        FrameImage.Source = ToBitmapSource(_frame);
        ApplyZoom(1.0, updateSlider: true);
        _uiReady = true;

        Loaded += (_, _) => SizeWindowToImage();
    }

    private void CanvasRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragStart = ToSourcePoint(e.GetPosition(CanvasRoot));
        CanvasRoot.CaptureMouse();

        _selection = new System.Windows.Rect(_dragStart, new System.Windows.Size(1, 1));
        DrawSelection(_selection);
    }

    private void CanvasRoot_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;
        var current = ToSourcePoint(e.GetPosition(CanvasRoot));
        var rect = NormalizeRect(_dragStart, current);
        _selection = rect;
        DrawSelection(rect);
    }

    private void CanvasRoot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        CanvasRoot.ReleaseMouseCapture();
        var current = ToSourcePoint(e.GetPosition(CanvasRoot));
        var rect = NormalizeRect(_dragStart, current);
        _selection = rect;
        DrawSelection(rect);
    }

    private void DrawSelection(System.Windows.Rect rect)
    {
        var displayRect = SourceRectToDisplay(rect);
        SelectionRect.Visibility = Visibility.Visible;
        System.Windows.Controls.Canvas.SetLeft(SelectionRect, displayRect.X);
        System.Windows.Controls.Canvas.SetTop(SelectionRect, displayRect.Y);
        SelectionRect.Width  = displayRect.Width;
        SelectionRect.Height = displayRect.Height;

        // Show normalised coords in status
        double nx = rect.X / _frame.Width;
        double ny = rect.Y / _frame.Height;
        double nw = rect.Width  / _frame.Width;
        double nh = rect.Height / _frame.Height;
        SelectionInfo.Text = $"x={nx:F4}  y={ny:F4}  w={nw:F4}  h={nh:F4}   " +
                             $"({(int)rect.X},{(int)rect.Y}  {(int)rect.Width}x{(int)rect.Height} px)";

        _hasSelection = rect.Width >= 1 && rect.Height >= 1;
        SelectButton.IsEnabled = _hasSelection;
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasSelection) return;

        SelectedRegion = new OcrRegion
        {
            X = Math.Round(_selection.X      / _frame.Width,  4),
            Y = Math.Round(_selection.Y      / _frame.Height, 4),
            W = Math.Round(_selection.Width  / _frame.Width,  4),
            H = Math.Round(_selection.Height / _frame.Height, 4),
        };

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _suppressZoomChange) return;
        ApplyZoom(e.NewValue, updateSlider: false);
    }

    private void SizeWindowToImage()
    {
        double chromeW = ActualWidth  - ImageScrollViewer.ActualWidth;
        double chromeH = ActualHeight - ImageScrollViewer.ActualHeight;
        var workArea   = SystemParameters.WorkArea;

        Width  = Math.Max(MinWidth,  Math.Min(_frame.Width  + chromeW, workArea.Width  * 0.95));
        Height = Math.Max(MinHeight, Math.Min(_frame.Height + chromeH, workArea.Height * 0.95));

        Dispatcher.InvokeAsync(() =>
        {
            if (ImageScrollViewer.ViewportWidth  >= _frame.Width &&
                ImageScrollViewer.ViewportHeight >= _frame.Height)
                ApplyZoom(1.0, updateSlider: true);
            else
                FitToViewport();
        }, DispatcherPriority.Loaded);
    }

    private void FitZoom_Click(object sender, RoutedEventArgs e) => FitToViewport();

    private void ImageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        double step = e.Delta > 0 ? 0.1 : -0.1;
        ZoomSlider.Value = Math.Clamp(ZoomSlider.Value + step, ZoomSlider.Minimum, ZoomSlider.Maximum);
        e.Handled = true;
    }

    private void FitToViewport()
    {
        if (!_uiReady) return;
        double vw = ImageScrollViewer.ViewportWidth;
        double vh = ImageScrollViewer.ViewportHeight;
        if (vw <= 0 || vh <= 0) return;
        double fit = Math.Min(vw / _frame.Width, vh / _frame.Height);
        ApplyZoom(Math.Clamp(fit, ZoomSlider.Minimum, ZoomSlider.Maximum), updateSlider: true);
    }

    private void ApplyZoom(double zoom, bool updateSlider)
    {
        _zoom = Math.Clamp(zoom, ZoomSlider.Minimum, ZoomSlider.Maximum);
        FrameImage.Width  = _frame.Width  * _zoom;
        FrameImage.Height = _frame.Height * _zoom;
        CanvasRoot.Width  = FrameImage.Width;
        CanvasRoot.Height = FrameImage.Height;
        HintText.Text = $"Drag on the image to select the OCR region. Zoom: {(int)Math.Round(_zoom * 100)}%";

        if (updateSlider)
        {
            _suppressZoomChange = true;
            ZoomSlider.Value = _zoom;
            _suppressZoomChange = false;
        }

        if (_hasSelection)
            DrawSelection(_selection);
    }

    private System.Windows.Point ToSourcePoint(System.Windows.Point displayPoint)
    {
        double z = Math.Max(0.001, _zoom);
        return ClampToFrame(new System.Windows.Point(displayPoint.X / z, displayPoint.Y / z));
    }

    private System.Windows.Rect SourceRectToDisplay(System.Windows.Rect sourceRect) =>
        new(sourceRect.X * _zoom, sourceRect.Y * _zoom, sourceRect.Width * _zoom, sourceRect.Height * _zoom);

    private System.Windows.Point ClampToFrame(System.Windows.Point p) =>
        new(Math.Clamp(p.X, 0, Math.Max(0, _frame.Width  - 1)),
            Math.Clamp(p.Y, 0, Math.Max(0, _frame.Height - 1)));

    private static System.Windows.Rect NormalizeRect(System.Windows.Point a, System.Windows.Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
            Math.Max(1, Math.Abs(a.X - b.X)), Math.Max(1, Math.Abs(a.Y - b.Y)));

    protected override void OnClosed(EventArgs e)
    {
        _frame.Dispose();
        base.OnClosed(e);
    }

    private static BitmapSource ToBitmapSource(Mat bgr)
    {
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        int stride = (int)bgra.Step();
        var buffer = new byte[stride * bgra.Rows];
        Marshal.Copy(bgra.Data, buffer, 0, buffer.Length);
        var bmp = BitmapSource.Create(bgra.Width, bgra.Height, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, buffer, stride);
        bmp.Freeze();
        return bmp;
    }
}
