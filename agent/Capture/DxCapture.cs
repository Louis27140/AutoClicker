using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MHWilds.Agent.Capture;

/// <summary>
/// Screen capture using the DXGI Desktop Duplication API.
///
/// Works with exclusive-fullscreen and borderless-windowed DX11/DX12 games.
/// Must be called from the same thread throughout its lifetime (GPU context).
///
/// Usage:
///   using var cap = new DxCapture(monitorIndex: 0);
///   if (cap.TryCapture()) { var jpeg = cap.GetLatestJpeg(quality: 75); }
/// </summary>
public sealed class DxCapture : ICapture
{
    private readonly ID3D11Device        _device;
    private readonly ID3D11DeviceContext _ctx;
    private          IDXGIOutputDuplication _dup;
    private          ID3D11Texture2D?    _staging;

    private byte[]? _bgraBuffer;   // reused per frame — not thread-safe by design
    private bool    _disposed;

    public int Width      { get; }
    public int Height     { get; }

    // Full-monitor capture: origin is always (0,0) on the primary monitor.
    // For secondary monitors, set monitorLeft/Top manually if needed.
    public int ScreenLeft => 0;
    public int ScreenTop  => 0;

    // ── Construction ───────────────────────────────────────────────────────────

    public DxCapture(int monitorIndex = 0)
    {
        // 1. Create a D3D11 hardware device with BGRA surface support.
        D3D11.D3D11CreateDevice(
            adapter      : null,
            driverType   : DriverType.Hardware,
            flags        : DeviceCreationFlags.BgraSupport,
            featureLevels: [FeatureLevel.Level_11_0],
            out _device!,
            out _,
            out _ctx!);

        // 2. Walk DXGI chain: Device → Adapter → Output → Output1 → Duplication.
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter    = dxgiDevice.GetAdapter();

        // Vortice 3.x: EnumOutputs(uint, out IDXGIOutput) — returns Result
        adapter.EnumOutputs((uint)monitorIndex, out IDXGIOutput rawOutput).CheckError();
        using var output  = rawOutput;
        using var output1 = output.QueryInterface<IDXGIOutput1>();

        var desc = output.Description;
        Width  = desc.DesktopCoordinates.Right  - desc.DesktopCoordinates.Left;
        Height = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;

        _dup     = output1.DuplicateOutput(_device);
        _staging = CreateStagingTexture(Width, Height);
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Attempt to acquire the latest desktop frame.
    /// Returns <c>true</c> when a new frame was captured.
    /// Returns <c>false</c> on timeout (no new frame) — safe to call in a tight loop.
    /// Throws <see cref="DxCaptureAccessLostException"/> when the duplication
    /// session must be recreated (resolution change, UAC, etc.).
    /// </summary>
    public bool TryCapture(int timeoutMs = 50)
    {
        // timeoutMs : int → uint (Vortice 3.x parameter type)
        var hr = _dup.AcquireNextFrame((uint)timeoutMs, out _, out var resource);

        // Qualify ResultCode to avoid ambiguity between Vortice.DXGI and Vortice.Direct3D11
        if (hr == Vortice.DXGI.ResultCode.AccessLost || hr == Vortice.DXGI.ResultCode.AccessDenied)
            throw new DxCaptureAccessLostException("Desktop duplication session lost.");

        if (hr.Failure) return false;   // timeout — no new frame

        using (resource)
        {
            using var frameTex = resource.QueryInterface<ID3D11Texture2D>();
            _ctx.CopyResource(_staging!, frameTex);
        }
        _dup.ReleaseFrame();

        // Map the staging texture and copy pixels row by row
        // (RowPitch may be wider than Width * 4 due to GPU alignment).
        var mapped = _ctx.Map(_staging!, 0, MapMode.Read, 0);
        try
        {
            int stride = Width * 4;
            if (_bgraBuffer is null || _bgraBuffer.Length != stride * Height)
                _bgraBuffer = new byte[stride * Height];

            for (int row = 0; row < Height; row++)
            {
                // RowPitch is uint in Vortice 3.x.
                // int * uint = long → nint + long has no direct operator → wrong Marshal.Copy overload.
                // Fix: cast RowPitch to int first (safe — pitch never exceeds int range).
                Marshal.Copy(
                    source     : mapped.DataPointer + row * (int)mapped.RowPitch,
                    destination: _bgraBuffer,
                    startIndex : row * stride,
                    length     : stride);
            }
        }
        finally
        {
            _ctx.Unmap(_staging!, 0);
        }

        return true;
    }

    /// <summary>
    /// Returns the latest captured frame compressed to JPEG.
    /// Returns <c>null</c> if no frame has been captured yet.
    /// </summary>
    public byte[]? GetLatestJpeg(int quality = 75)
    {
        if (_bgraBuffer is null) return null;
        return BgraToJpeg(_bgraBuffer, Width, Height, quality);
    }

    /// <summary>
    /// Returns raw BGRA bytes (Width × Height × 4), or <c>null</c> if no frame yet.
    /// The returned array is reused between frames — copy if you need to hold it.
    /// </summary>
    public byte[]? GetLatestBgra() => _bgraBuffer;

    // ── Helpers ────────────────────────────────────────────────────────────────

    private ID3D11Texture2D CreateStagingTexture(int w, int h) =>
        _device.CreateTexture2D(new Texture2DDescription
        {
            Width             = (uint)w,   // uint in Vortice 3.x (matches native D3D11_TEXTURE2D_DESC)
            Height            = (uint)h,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Staging,
            BindFlags         = BindFlags.None,
            CPUAccessFlags    = CpuAccessFlags.Read,  // native naming: D3D11_CPU_ACCESS_FLAG
            MiscFlags         = ResourceOptionFlags.None,
        });

    internal static byte[] BgraToJpeg(byte[] bgra, int w, int h, int quality)
    {
        // GDI+ bitmap is BGRA in memory — matches what we copied from the GPU.
        using var bmp     = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var       bmpData = bmp.LockBits(new Rectangle(0, 0, w, h),
                                          ImageLockMode.WriteOnly,
                                          PixelFormat.Format32bppArgb);
        Marshal.Copy(bgra, 0, bmpData.Scan0, bgra.Length);
        bmp.UnlockBits(bmpData);

        var encoder = ImageCodecInfo.GetImageEncoders()
                          .First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);

        using var ms = new MemoryStream();
        bmp.Save(ms, encoder, ep);
        return ms.ToArray();
    }

    // ── Disposal ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _staging?.Dispose();
        _dup.Dispose();
        _ctx.Dispose();
        _device.Dispose();
    }
}

public sealed class DxCaptureAccessLostException(string message) : Exception(message);
