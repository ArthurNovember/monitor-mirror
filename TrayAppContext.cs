using System.Windows.Forms;

namespace MonitorMirror;

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly Config _config;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _monitorMenu;
    private readonly HotkeyWindow _hotkeyWindow;

    private Screen _targetScreen;
    private MirrorOverlayForm _overlay;
    private bool _isMirroring;

    public TrayAppContext()
    {
        _config = Config.Load();
        _targetScreen = PickInitialScreen(_config.SelectedMonitorDeviceName);

        _toggleItem = new ToolStripMenuItem("Zrcadlit  (Ctrl+Alt+Z)", null, (_, _) => ToggleMirroring());
        _monitorMenu = new ToolStripMenuItem("Vybrat monitor");
        var exitItem = new ToolStripMenuItem("Konec", null, (_, _) => ExitApp());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_toggleItem);
        menu.Items.Add(_monitorMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (_, _) => ToggleMirroring();

        _overlay = CreateOverlay(_targetScreen);

        _hotkeyWindow = new HotkeyWindow();
        _hotkeyWindow.HotkeyPressed += ToggleMirroring;
        if (!_hotkeyWindow.Register(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, (uint)Keys.Z))
        {
            _trayIcon.ShowBalloonTip(4000, "MonitorMirror",
                "Nepodařilo se zaregistrovat zkratku Ctrl+Alt+Z (možná ji používá jiná aplikace). Zrcadlení lze zapnout přes ikonu v liště.",
                ToolTipIcon.Warning);
        }

        RebuildMonitorMenu();
        UpdateTrayUi();
    }

    private static Screen PickInitialScreen(string? savedDeviceName)
    {
        if (savedDeviceName != null)
        {
            var saved = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == savedDeviceName);
            if (saved != null)
            {
                return saved;
            }
        }

        // Default: the monitor viewed through a mirror is typically the non-primary one.
        return Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private MirrorOverlayForm CreateOverlay(Screen screen)
    {
        var overlay = new MirrorOverlayForm(screen);
        overlay.RevertedByClick += OnRevertedByClick;
        overlay.CaptureFailed += OnCaptureFailed;
        return overlay;
    }

    private void ToggleMirroring()
    {
        if (_isMirroring)
        {
            _overlay.StopMirroring();
            _isMirroring = false;
        }
        else
        {
            _overlay.StartMirroring();
            _isMirroring = true;
        }

        UpdateTrayUi();
    }

    private void OnRevertedByClick()
    {
        _isMirroring = false;
        UpdateTrayUi();
    }

    private void OnCaptureFailed(Exception ex)
    {
        _isMirroring = false;
        UpdateTrayUi();
        _trayIcon.ShowBalloonTip(4000, "MonitorMirror", $"Zachytávání obrazu selhalo: {ex.Message}", ToolTipIcon.Error);
    }

    private void SetTargetScreen(Screen screen)
    {
        if (screen.DeviceName == _targetScreen.DeviceName)
        {
            return;
        }

        if (_isMirroring)
        {
            _overlay.StopMirroring();
            _isMirroring = false;
        }

        _overlay.RevertedByClick -= OnRevertedByClick;
        _overlay.CaptureFailed -= OnCaptureFailed;
        _overlay.Dispose();

        _targetScreen = screen;
        _overlay = CreateOverlay(_targetScreen);

        _config.SelectedMonitorDeviceName = _targetScreen.DeviceName;
        _config.Save();

        RebuildMonitorMenu();
        UpdateTrayUi();
    }

    private void RebuildMonitorMenu()
    {
        _monitorMenu.DropDownItems.Clear();

        var screens = Screen.AllScreens;
        for (var i = 0; i < screens.Length; i++)
        {
            var screen = screens[i];
            var label = $"Monitor {i + 1}: {screen.Bounds.Width}x{screen.Bounds.Height}{(screen.Primary ? " (primární)" : "")}";
            var item = new ToolStripMenuItem(label)
            {
                Checked = screen.DeviceName == _targetScreen.DeviceName,
            };
            item.Click += (_, _) => SetTargetScreen(screen);
            _monitorMenu.DropDownItems.Add(item);
        }
    }

    private void UpdateTrayUi()
    {
        _toggleItem.Checked = _isMirroring;
        _trayIcon.Text = _isMirroring ? "MonitorMirror – zapnuto" : "MonitorMirror – vypnuto";
    }

    private void ExitApp()
    {
        if (_isMirroring)
        {
            _overlay.StopMirroring();
        }

        _hotkeyWindow.Dispose();
        _overlay.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        ExitThread();
    }
}
