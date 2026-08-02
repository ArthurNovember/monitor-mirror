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
    private readonly Screen _targetScreen;
    private readonly object _frameLock = new();

    // Double-buffered: the capture thread always writes into whichever bitmap is
    // NOT currently referenced by _displayFrame, then swaps the reference under
    // _frameLock. That keeps the lock held only for the swap itself (nanoseconds)
    // instead of for the whole capture, so OnPaint never stalls waiting on it.
    private Bitmap? _bufferA;
    private Bitmap? _bufferB;
    private Bitmap? _displayFrame;

    private Thread? _captureThread;
    private volatile bool _running;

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
        _bufferA = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        _bufferB = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        _displayFrame = _bufferA;

        Bounds = bounds;
        Show();

        _running = true;
        _captureThread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "MonitorMirror-Capture",
            Priority = ThreadPriority.AboveNormal,
        };
        _captureThread.Start();
    }

    public void StopMirroring()
    {
        _running = false;
        _captureThread?.Join(500);
        _captureThread = null;

        // MouseDown implicitly grabs mouse capture on this window so it would still get
        // MouseUp even if the pointer moved elsewhere before release. Since HandleClick
        // hides the window synchronously from within that same MouseDown, the capture
        // never gets released via the normal MouseUp path - it stays stuck on this
        // (now hidden) HWND, so Windows keeps routing every subsequent click anywhere on
        // any monitor to it instead of whatever the user actually clicked on. Releasing
        // it here restores normal click routing everywhere else.
        Capture = false;

        Hide();

        lock (_frameLock)
        {
            _displayFrame = null;
            _bufferA?.Dispose();
            _bufferA = null;
            _bufferB?.Dispose();
            _bufferB = null;
        }
    }

    private void HandleClick()
    {
        StopMirroring();
        RevertedByClick?.Invoke();
    }

    /// <summary>
    /// Runs on a dedicated background thread using DXGI Desktop Duplication, which
    /// hands us frames straight from the GPU's composited output and blocks inside
    /// AcquireNextFrame until the display actually changes (or times out) - so it
    /// naturally paces itself to the real refresh rate without a manual sleep loop,
    /// and does no work at all while the desktop is static.
    /// </summary>
    private void CaptureLoop()
    {
        const int AcquireTimeoutMs = 200;

        DesktopDuplicationCapture capture;
        try
        {
            var bounds = _targetScreen.Bounds;
            capture = new DesktopDuplicationCapture(_targetScreen.DeviceName, bounds.Width, bounds.Height);
        }
        catch (Exception ex)
        {
            RaiseCaptureFailed(ex);
            return;
        }

        var captureTarget = _bufferB!;
        try
        {
            while (_running)
            {
                bool gotFrame;
                try
                {
                    gotFrame = capture.TryCaptureFrame(captureTarget, AcquireTimeoutMs);
                }
                catch (DesktopDuplicationAccessLostException)
                {
                    capture.Dispose();
                    var bounds = _targetScreen.Bounds;
                    capture = new DesktopDuplicationCapture(_targetScreen.DeviceName, bounds.Width, bounds.Height);
                    continue;
                }

                if (!gotFrame)
                {
                    continue;
                }

                lock (_frameLock)
                {
                    if (_displayFrame == null)
                    {
                        break;
                    }

                    _displayFrame = captureTarget;
                }

                captureTarget = ReferenceEquals(captureTarget, _bufferA) ? _bufferB! : _bufferA!;
                RequestRepaint();
            }
        }
        catch (Exception ex)
        {
            RaiseCaptureFailed(ex);
        }
        finally
        {
            capture.Dispose();
        }
    }

    private void RequestRepaint()
    {
        if (!_running || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(Invalidate));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void RaiseCaptureFailed(Exception ex)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() =>
            {
                StopMirroring();
                CaptureFailed?.Invoke(ex);
            }));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Skip: the whole client area is repainted every frame in OnPaint.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        lock (_frameLock)
        {
            if (_displayFrame == null)
            {
                return;
            }

            var g = e.Graphics;
            g.TranslateTransform(_displayFrame.Width, 0);
            g.ScaleTransform(-1, 1);
            g.DrawImageUnscaled(_displayFrame, 0, 0);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopMirroring();
        }

        base.Dispose(disposing);
    }
}
