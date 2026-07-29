using System.Text.Json;

namespace MonitorMirror;

internal sealed class Config
{
    public string? SelectedMonitorDeviceName { get; set; }

    private static string FilePath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MonitorMirror");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "config.json");
        }
    }

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var config = JsonSerializer.Deserialize<Config>(json);
                if (config != null)
                {
                    return config;
                }
            }
        }
        catch
        {
            // Corrupt or unreadable config: fall back to defaults.
        }

        return new Config();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json);
        }
        catch
        {
            // Best-effort persistence; not fatal if it fails.
        }
    }
}
