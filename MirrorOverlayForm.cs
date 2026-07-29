using System.Drawing.Imaging;
using System.Windows.Forms;

namespace MonitorMirror;

/// <summary>
/// Fullscreen, topmost, borderless window placed exactly over the target monitor.
/// It continuously captures that same monitor's real content (excluding itself,
/// via WDA_EXCLUDEFROMCAPTURE) and redraws it horizontally flipped, so a physical
/// mirror pointed at the monitor shows a correctly oriented image.
///
/// Any mouse click is treated as "give up on this frame, hand control back":
/// there is no attempt to remap cursor position or forward the click through the
/// flipped image, the overlay just hides itself immediately.
/// </summary>
internal sealed class MirrorOverlayForm : Form
{
    private const int FrameIntervalMs = 33; // ~30 fps

    private readonly Screen _targetScreen;
    private readonly System.Windows.Forms.Timer _timer;
    private Bitmap? _frame;
    private Graphics? _captureGraphics;

    public event Action? RevertedByClick;
    public event Action<Exception>? CaptureFailed;

    public MirrorOverlayForm(Screen targetScreen)
    {
        _targetScreen = targetScreen;

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = _targetScreen.Bounds;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "MonitorMirror overlay";

        _timer = new System.Windows.Forms.Timer { Interval = FrameIntervalMs };
        _timer.Tick += (_, _) => CaptureAndRedraw();

        MouseDown += (_, _) => HandleClick();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_NOACTIVATE: don't steal focus from whatever the user was doing
            // when the overlay appears; it should just sit visually on top.
            const int WS_EX_NOACTIVATE = 0x08000000;
            cp.ExStyle |= WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void StartMirroring()
    {
        var bounds = _targetScreen.Bounds;
        _frame = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        _captureGraphics = Graphics.FromImage(_frame);

        Bounds = bounds;
        Show();
        CaptureAndRedraw();
        _timer.Start();
    }

    public void StopMirroring()
    {
        _timer.Stop();
        Hide();
        _captureGraphics?.Dispose();
        _captureGraphics = null;
        _frame?.Dispose();
        _frame = null;
    }

    private void HandleClick()
    {
        StopMirroring();
        RevertedByClick?.Invoke();
    }

    private void CaptureAndRedraw()
    {
        if (_frame == null || _captureGraphics == null)
        {
            return;
        }

        try
        {
            _captureGraphics.CopyFromScreen(_targetScreen.Bounds.Location, Point.Empty, _targetScreen.Bounds.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex)
        {
            StopMirroring();
            CaptureFailed?.Invoke(ex);
            return;
        }

        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Skip: the whole client area is repainted every frame in OnPaint.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_frame == null)
        {
            return;
        }

        var g = e.Graphics;
        g.TranslateTransform(_frame.Width, 0);
        g.ScaleTransform(-1, 1);
        g.DrawImageUnscaled(_frame, 0, 0);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _captureGraphics?.Dispose();
            _frame?.Dispose();
        }

        base.Dispose(disposing);
    }
}
