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

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
