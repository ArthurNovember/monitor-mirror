using System.Drawing.Imaging;

namespace MonitorMirror;

/// <summary>
/// A Bitmap backed by a GDI DIB section instead of GDI+'s own internal allocation, paired
/// with the native HBITMAP handle for that same memory. The capture thread writes into
/// <see cref="Bitmap"/> exactly as it would any other 32bpp Bitmap (via LockBits), but
/// because that memory *is* a DIB section, presenting a frame no longer needs a
/// Bitmap.GetHbitmap() call to get something GDI can hand to UpdateLayeredWindow - that
/// call does a full extra copy of the frame on top of the one capture already did.
/// <see cref="HBitmap"/> can be selected into a DC directly, skipping that copy entirely.
/// </summary>
internal sealed class DibBuffer : IDisposable
{
    public Bitmap Bitmap { get; }
    public IntPtr HBitmap { get; }

    private DibBuffer(Bitmap bitmap, IntPtr hBitmap)
    {
        Bitmap = bitmap;
        HBitmap = hBitmap;
    }

    public static DibBuffer Create(int width, int height)
    {
        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = width,
                // Negative height requests a top-down DIB, so row 0 in the DIB's memory
                // is the top row of the image - matching what LockBits/Scan0 assume
                // elsewhere in this app (e.g. DesktopDuplicationCapture's flip-copy).
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            },
        };

        var hBitmap = NativeMethods.CreateDIBSection(IntPtr.Zero, ref bmi, NativeMethods.DIB_RGB_COLORS, out var pixels, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || pixels == IntPtr.Zero)
        {
            throw new InvalidOperationException("Nepodařilo se vytvořit DIB sekci pro zrcadlený snímek.");
        }

        var stride = width * 4;
        var bitmap = new Bitmap(width, height, stride, PixelFormat.Format32bppRgb, pixels);
        return new DibBuffer(bitmap, hBitmap);
    }

    public void Dispose()
    {
        Bitmap.Dispose();
        NativeMethods.DeleteObject(HBitmap);
    }
}
