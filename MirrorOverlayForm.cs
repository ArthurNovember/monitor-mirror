using System.Threading;
using System.Windows.Forms;

namespace MonitorMirror;

/// <summary>
/// Fullscreen, topmost, borderless window placed exactly over the target monitor.
/// It continuously captures that same monitor's real content, already horizontally
/// flipped by <see cref="DesktopDuplicationCapture"/>, and paints it as-is, so a
/// physical mirror pointed at the monitor shows a correctly oriented image.
///
/// Capturing a monitor that this very window covers is self-referential unless the
/// window is excluded from the capture, which WDA_EXCLUDEFROMCAPTURE does. On this
/// display configuration that flag has a confirmed DWM bug, though: once the user's
/// focus moves to a window on a different monitor, Windows can stop presenting a
/// WDA_EXCLUDEFROMCAPTURE window to the *physical display* entirely (not just to
/// capture) - it sticks on whatever it last showed until the window is hidden/shown
/// again. This reproduces identically across two unrelated capture backends (DXGI
/// Desktop Duplication and Windows.Graphics.Capture) and isn't prevented by
/// SetThreadExecutionState/ES_DISPLAY_REQUIRED, which rules out general power/idle
/// throttling as the cause - it's specifically DWM's handling of this one window
/// attribute on this system. No public fix is documented (see the many independent
/// WDA_EXCLUDEFROMCAPTURE/DWM interaction reports on GitHub and Microsoft Q&A), and the
/// only alternative self-exclusion technique tried - briefly toggling the window fully
/// transparent around each capture instead of ever setting the display affinity - does
/// avoid the freeze, but at the cost of a real, visible flicker every time a frame is
/// captured, which is not an acceptable tradeoff here.
///
/// So the display affinity stays in place (no flicker: it's real exclusion, not a
/// visibility trick). On top of that, content reaches the screen through
/// UpdateLayeredWindow (see <see cref="PresentCurrentFrame"/>) instead of the normal
/// WM_PAINT/GDI redirection-surface path a plain painted window uses - a completely
/// different DWM composition code path, on the theory that the freeze lives specifically
/// in how DWM manages a WDA_EXCLUDEFROMCAPTURE window's *redirection surface* once its
/// display is deprioritized, which a layered window pushed via UpdateLayeredWindow
/// doesn't have in the same way. <see cref="_affinityRefresh"/> periodically re-applies
/// the display affinity - WDA_NONE then immediately back to WDA_EXCLUDEFROMCAPTURE - and
/// a WinEventHook (<see cref="_foregroundChangedDelegate"/>) does the same the instant
/// any window gains focus, as further, independent attempts to keep whatever DWM state
/// backs the exclusion from ever going stale (there is no reliable way to detect the
/// freeze from inside this process to react to it after the fact: the capture pipeline
/// keeps reporting success even while DWM has stopped presenting the result).
/// SetThreadExecutionState and a steady fixed-rate re-present
/// (<see cref="_keepAliveRepaint"/>) remain as additional, independent defenses against
/// the broader class of "this display got deprioritized" problems.
///
/// The capture backend is also known to occasionally block a native call (typically
/// AcquireNextFrame or the Map that follows it) for far longer than the timeout it was
/// given - this has been observed in practice, not just in theory, and there is no
/// safe way to abort a thread stuck inside native code. So capture runs in "sessions":
/// each StartMirroring/watchdog-recovery bumps <see cref="_generation"/> and starts a
/// fresh thread with its own device and buffers. A watchdog timer checks that the
/// current session is still making progress; if it stalls, a new session is started
/// and the old one is simply abandoned rather than joined - if it ever wakes back up,
/// it notices its generation is stale and exits quietly without touching anything the
/// new session owns.
///
/// Any mouse click is treated as "give up on this frame, hand control back":
/// there is no attempt to remap cursor position or forward the click through the
/// flipped image, the overlay just hides itself immediately.
/// </summary>
internal sealed class MirrorOverlayForm : Form
{
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WatchdogStallThreshold = TimeSpan.FromSeconds(2);

    private readonly Screen _targetScreen;
    private readonly object _frameLock = new();

    private DibBuffer? _displayFrame;

    // Created once and reused for every PresentCurrentFrame call - recreating a memory
    // DC every frame (the original UpdateLayeredWindow implementation did, via
    // CreateCompatibleDC/DeleteDC around every single present) is pure waste once frames
    // are already DIB-backed (see DibBuffer): presenting a different buffer is just a
    // SelectObject away, no new DC needed.
    private IntPtr _presentDC;

    // 0 means "not mirroring". Otherwise identifies the one capture session that is
    // currently allowed to publish frames; bumped by every StartSession call (normal
    // start or watchdog recovery) so a superseded thread can recognize itself as stale.
    private volatile int _runningGeneration;
    private int _generation;
    private long _lastActivityTicks;
    private System.Threading.Timer? _watchdog;

    // See class remarks: a cheap, independent defense against DWM deprioritizing this
    // display's composition, by continuously giving it something to do regardless of
    // whether a fresh capture frame actually arrived.
    private System.Windows.Forms.Timer? _keepAliveRepaint;

    // See class remarks: periodically re-applies WDA_EXCLUDEFROMCAPTURE to keep
    // whatever DWM state backs it from going stale. Neither WDA_NONE nor
    // WDA_EXCLUDEFROMCAPTURE affect what's actually drawn on the physical screen -
    // only what capture APIs see - so this cannot itself cause visible flicker.
    private System.Windows.Forms.Timer? _affinityRefresh;

    // Fires the same refresh immediately on every system-wide foreground-window
    // change, rather than waiting for the next periodic tick - the freeze is
    // triggered by exactly that transition, so reacting right at the moment it
    // happens gives DWM the best chance to never let its state go stale in the
    // first place. The delegate is kept in a field so the GC can't collect it out
    // from under the unmanaged callback registered with SetWinEventHook.
    private NativeMethods.WinEventDelegate? _foregroundChangedDelegate;
    private IntPtr _foregroundChangedHook;

    public event Action? RevertedByClick;
    public event Action<Exception>? CaptureFailed;

    public MirrorOverlayForm(Screen targetScreen)
    {
        _targetScreen = targetScreen;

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
            // WS_EX_LAYERED: required for UpdateLayeredWindow (see class remarks) to
            // push content directly instead of going through WM_PAINT.
            const int WS_EX_NOACTIVATE = 0x08000000;
            cp.ExStyle |= WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED;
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
        Show();

        // See class remarks: without this, Windows can decide this (secondary,
        // unfocused) monitor is idle and deprioritize DWM's composition of it.
        NativeMethods.SetThreadExecutionState(
            NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED);

        StartSession();
        _watchdog ??= new System.Threading.Timer(_ => CheckWatchdog(), null, WatchdogInterval, WatchdogInterval);

        if (_keepAliveRepaint == null)
        {
            _keepAliveRepaint = new System.Windows.Forms.Timer { Interval = 16 };
            _keepAliveRepaint.Tick += (_, _) =>
            {
                if (_runningGeneration != 0)
                {
                    PresentCurrentFrame();
                }
            };
        }

        _keepAliveRepaint.Start();

        if (_affinityRefresh == null)
        {
            _affinityRefresh = new System.Windows.Forms.Timer { Interval = 500 };
            _affinityRefresh.Tick += (_, _) => RefreshExclusion();
        }

        _affinityRefresh.Start();

        if (_foregroundChangedDelegate == null)
        {
            _foregroundChangedDelegate = (_, _, _, _, _, _, _) => RefreshExclusion();
        }

        _foregroundChangedHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _foregroundChangedDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);
    }

    /// <summary>
    /// Re-applies WDA_EXCLUDEFROMCAPTURE and forces this window back to the top of the
    /// Z order (see class remarks). Called both periodically and immediately on every
    /// foreground-window change; neither action affects what's actually drawn on the
    /// physical screen, so this cannot itself cause visible flicker.
    /// </summary>
    private void RefreshExclusion()
    {
        if (_runningGeneration == 0 || !IsHandleCreated)
        {
            return;
        }

        NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WDA_NONE);
        NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Starts one capture session: a new generation, a new background thread, and (inside
    /// that thread) a new DesktopDuplicationCapture and its own pair of buffers. Called
    /// both for a normal start and for watchdog-triggered recovery, which is why it does
    /// not touch _displayFrame - recovery should keep showing the last good frame rather
    /// than flash to blank while the new session spins up.
    /// </summary>
    private void StartSession()
    {
        var generation = ++_generation;
        _runningGeneration = generation;
        MarkActivity();

        Bounds = _targetScreen.Bounds;

        var thread = new Thread(() => CaptureLoop(generation))
        {
            IsBackground = true,
            Name = "MonitorMirror-Capture",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
    }

    private void CheckWatchdog()
    {
        if (_runningGeneration == 0)
        {
            return;
        }

        var last = new DateTime(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);
        if (DateTime.UtcNow - last <= WatchdogStallThreshold)
        {
            return;
        }

        // Runs on a threadpool thread (System.Threading.Timer), not the UI thread - and
        // deliberately so: if the UI thread were itself wedged behind the stuck capture
        // thread, a UI-thread-based timer would never fire either.
        if (!IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() =>
            {
                if (_runningGeneration != 0)
                {
                    StartSession();
                }
            }));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void MarkActivity()
    {
        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
    }

    public void StopMirroring()
    {
        _runningGeneration = 0;
        _watchdog?.Dispose();
        _watchdog = null;
        _keepAliveRepaint?.Stop();
        _affinityRefresh?.Stop();
        if (_foregroundChangedHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundChangedHook);
            _foregroundChangedHook = IntPtr.Zero;
        }

        NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS);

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
        }
    }

    private void HandleClick()
    {
        StopMirroring();
        RevertedByClick?.Invoke();
    }

    /// <summary>
    /// Runs on a dedicated background thread for the duration of one capture session
    /// (see class remarks) using DXGI Desktop Duplication, which hands us frames straight
    /// from the GPU's composited output and blocks inside AcquireNextFrame until the
    /// display actually changes (or times out) - so it naturally paces itself to the real
    /// refresh rate without a manual sleep loop, and does no work at all while the desktop
    /// is static.
    /// </summary>
    private void CaptureLoop(int generation)
    {
        const int AcquireTimeoutMs = 200;

        var bounds = _targetScreen.Bounds;
        var bufferA = DibBuffer.Create(bounds.Width, bounds.Height);
        var bufferB = DibBuffer.Create(bounds.Width, bounds.Height);

        DesktopDuplicationCapture capture;
        try
        {
            capture = new DesktopDuplicationCapture(_targetScreen.DeviceName, bounds.Width, bounds.Height);
        }
        catch (Exception ex)
        {
            bufferA.Dispose();
            bufferB.Dispose();
            RaiseCaptureFailed(ex, generation);
            return;
        }

        var captureTarget = bufferB;
        try
        {
            while (_runningGeneration == generation)
            {
                bool gotFrame;
                try
                {
                    gotFrame = capture.TryCaptureFrame(captureTarget.Bitmap, AcquireTimeoutMs);
                }
                catch (DesktopDuplicationAccessLostException)
                {
                    MarkActivity();
                    capture.Dispose();
                    capture = new DesktopDuplicationCapture(_targetScreen.DeviceName, bounds.Width, bounds.Height);
                    continue;
                }

                MarkActivity();

                if (!gotFrame)
                {
                    continue;
                }

                lock (_frameLock)
                {
                    if (_runningGeneration != generation)
                    {
                        break;
                    }

                    _displayFrame = captureTarget;
                }

                captureTarget = ReferenceEquals(captureTarget, bufferA) ? bufferB : bufferA;
                RequestRepaint(generation);
            }
        }
        catch (Exception ex)
        {
            RaiseCaptureFailed(ex, generation);
        }
        finally
        {
            capture.Dispose();

            // Only this thread ever writes into bufferA/bufferB, but _displayFrame may
            // still be pointing at one of them (e.g. a stall recovery kept the last good
            // frame showing while this - now superseded - session was on its way out).
            // Clear it under the lock before disposing so PresentCurrentFrame can never
            // observe a disposed Bitmap.
            lock (_frameLock)
            {
                if (ReferenceEquals(_displayFrame, bufferA) || ReferenceEquals(_displayFrame, bufferB))
                {
                    _displayFrame = null;
                }
            }

            bufferA.Dispose();
            bufferB.Dispose();
        }
    }

    private void RequestRepaint(int generation)
    {
        if (_runningGeneration != generation || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(PresentCurrentFrame));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void RaiseCaptureFailed(Exception ex, int generation)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() =>
            {
                if (_runningGeneration != generation)
                {
                    // A newer session (e.g. a watchdog recovery) already superseded this
                    // one; this failure is stale news and must not stop the new session.
                    return;
                }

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

    /// <summary>
    /// Pushes _displayFrame straight to the screen via UpdateLayeredWindow instead of
    /// through WM_PAINT (see class remarks). Must run on the UI thread - callers use
    /// BeginInvoke.
    ///
    /// Reads _displayFrame under _frameLock and keeps holding that lock for the whole
    /// native present, not just the read: the capture thread only ever writes into
    /// whichever buffer _displayFrame does NOT currently reference, and only reassigns
    /// _displayFrame (making the buffer we're about to present a write target again)
    /// under the same lock (see CaptureLoop) - so holding it here for the full
    /// SelectObject+UpdateLayeredWindow duration is what guarantees the capture thread
    /// can't start overwriting this exact frame out from under us mid-present.
    /// </summary>
    private void PresentCurrentFrame()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        lock (_frameLock)
        {
            if (_displayFrame == null)
            {
                return;
            }

            // _displayFrame.HBitmap *is* the DIB section the capture thread wrote the
            // flipped frame into (see DibBuffer) - selecting it directly is what lets
            // this skip the Bitmap.GetHbitmap() call (a full extra frame copy) the
            // original UpdateLayeredWindow implementation needed.
            _presentDC = _presentDC != IntPtr.Zero ? _presentDC : NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            var oldBitmap = NativeMethods.SelectObject(_presentDC, _displayFrame.HBitmap);
            try
            {
                var screenDC = NativeMethods.GetDC(IntPtr.Zero);
                try
                {
                    var size = new NativeMethods.SIZE { cx = _displayFrame.Bitmap.Width, cy = _displayFrame.Bitmap.Height };
                    var srcPoint = new NativeMethods.POINT { X = 0, Y = 0 };
                    var dstPoint = new NativeMethods.POINT { X = Bounds.X, Y = Bounds.Y };
                    // _displayFrame is already flipped (see class remarks) and fully
                    // opaque - ULW_OPAQUE tells Windows to ignore per-pixel alpha and
                    // just use the RGB values directly, so the DIB section doesn't need
                    // a real (premultiplied) alpha channel.
                    var blend = new NativeMethods.BLENDFUNCTION { SourceConstantAlpha = 255 };
                    NativeMethods.UpdateLayeredWindow(
                        Handle, screenDC, ref dstPoint, ref size, _presentDC, ref srcPoint, 0, ref blend, NativeMethods.ULW_OPAQUE);
                }
                finally
                {
                    NativeMethods.ReleaseDC(IntPtr.Zero, screenDC);
                }
            }
            finally
            {
                NativeMethods.SelectObject(_presentDC, oldBitmap);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopMirroring();
            _keepAliveRepaint?.Dispose();
            _affinityRefresh?.Dispose();
            if (_presentDC != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(_presentDC);
                _presentDC = IntPtr.Zero;
            }
        }

        base.Dispose(disposing);
    }
}
