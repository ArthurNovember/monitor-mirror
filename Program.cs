namespace MonitorMirror;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var singleInstanceMutex = new Mutex(true, "MonitorMirror-SingleInstance-1F3E9C2A", out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show("MonitorMirror už běží (viz ikona v liště).", "MonitorMirror",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        DisableBackgroundThrottling();

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }

    /// <summary>
    /// Opts this process out of EcoQoS (see NativeMethods.ProcessPowerThrottling remarks).
    /// The whole point of this app is to keep capturing and redrawing at full speed while
    /// the user's actual attention - and therefore Windows' foreground focus - is on some
    /// other window; without this, Windows throttles it the moment that happens.
    /// </summary>
    private static void DisableBackgroundThrottling()
    {
        var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0, // 0 under this control mask = execution speed throttling forced off
        };

        NativeMethods.SetProcessInformation(
            NativeMethods.GetCurrentProcess(),
            NativeMethods.ProcessPowerThrottling,
            ref state,
            (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.PROCESS_POWER_THROTTLING_STATE>());
    }
}
