using System.Drawing.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MonitorMirror;

/// <summary>
/// Thrown when the DXGI duplication session becomes invalid (display mode change,
/// secure desktop / UAC prompt, another exclusive capture session, GPU reset, ...).
/// The caller is expected to recreate the <see cref="DesktopDuplicationCapture"/>.
/// </summary>
internal sealed class DesktopDuplicationAccessLostException : Exception
{
}

/// <summary>
/// Captures a single monitor via DXGI Desktop Duplication instead of GDI BitBlt.
/// Frames come straight from the GPU's composited output (the same mechanism OBS
/// and the Xbox Game Bar use), which is roughly an order of magnitude faster than
/// <c>Graphics.CopyFromScreen</c> on a modern, DWM-composited desktop.
/// </summary>
internal sealed class DesktopDuplicationCapture : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private readonly int _width;
    private readonly int _height;

    public DesktopDuplicationCapture(string deviceName, int width, int height)
    {
        _width = width;
        _height = height;

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        IDXGIAdapter1? matchedAdapter = null;
        IDXGIOutput? matchedOutput = null;

        for (uint adapterIndex = 0; factory.EnumAdapters1(adapterIndex, out var adapter).Success; adapterIndex++)
        {
            var found = false;
            for (uint outputIndex = 0; adapter.EnumOutputs(outputIndex, out var output).Success; outputIndex++)
            {
                if (output.Description.DeviceName == deviceName)
                {
                    matchedAdapter = adapter;
                    matchedOutput = output;
                    found = true;
                    break;
                }

                output.Dispose();
            }

            if (found)
            {
                break;
            }

            adapter.Dispose();
        }

        if (matchedAdapter == null || matchedOutput == null)
        {
            throw new InvalidOperationException($"Nepodařilo se najít DXGI výstup pro monitor {deviceName}.");
        }

        using (matchedAdapter)
        using (matchedOutput)
        using (var output1 = matchedOutput.QueryInterface<IDXGIOutput1>())
        {
            var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
            D3D11.D3D11CreateDevice(matchedAdapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, featureLevels, out _device!, out _context!).CheckError();

            _duplication = output1.DuplicateOutput(_device);
        }

        var stagingDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        _staging = _device.CreateTexture2D(in stagingDesc);
    }

    /// <returns>
    /// True if a new frame was written into <paramref name="bitmap"/>; false if the
    /// desktop hasn't changed within <paramref name="timeoutMs"/> (the previous frame
    /// is still valid and doesn't need repainting).
    /// </returns>
    public bool TryCaptureFrame(Bitmap bitmap, int timeoutMs)
    {
        var result = _duplication.AcquireNextFrame((uint)timeoutMs, out _, out var desktopResource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            return false;
        }

        if (result == Vortice.DXGI.ResultCode.AccessLost)
        {
            throw new DesktopDuplicationAccessLostException();
        }

        result.CheckError();

        try
        {
            using var texture = desktopResource.QueryInterface<ID3D11Texture2D>();
            _context.CopyResource(_staging, texture);
        }
        finally
        {
            desktopResource.Dispose();
            _duplication.ReleaseFrame();
        }

        var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            CopyToBitmap(mapped, bitmap);
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }

        return true;
    }

    /// <summary>
    /// Copies the captured frame into <paramref name="bitmap"/>, flipping it
    /// horizontally in the same pass. Doing the mirror here - once, per row, on this
    /// background thread - means the UI thread's OnPaint can be a plain untransformed
    /// blit instead of an affine-transformed GDI+ draw, which is the more expensive of
    /// the two ways to touch every pixel of a full-monitor frame every time it changes.
    ///
    /// Reads and writes go straight through native pointers (one pixel is exactly one
    /// uint - BGRA - so reversing by uint reverses pixel order without disturbing the
    /// byte order within a pixel) instead of round-tripping each row through a managed
    /// array: one pass over the frame instead of copy-in, reverse, copy-out.
    /// </summary>
    private unsafe void CopyToBitmap(MappedSubresource mapped, Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, _width, _height);
        var bits = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var srcRowPitch = (int)mapped.RowPitch;
            var dstStride = bits.Stride;
            var width = _width;
            for (var y = 0; y < _height; y++)
            {
                var srcRow = (uint*)(mapped.DataPointer + y * srcRowPitch);
                var dstRow = (uint*)(bits.Scan0 + y * dstStride);
                for (var x = 0; x < width; x++)
                {
                    dstRow[x] = srcRow[width - 1 - x];
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bits);
        }
    }

    public void Dispose()
    {
        _staging.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
