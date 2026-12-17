using System.IO;
using System.Text.Json;

namespace TorControl.Services;

public sealed class AppSettings
{
    public int SocksPort { get; set; } = 9050;
    public int Hops { get; set; } = 3;
    public bool AutoConnect { get; set; } = true;
    public bool KeepOpen { get; set; }
    public bool HideNodeAddresses { get; set; }
    public bool OnionNoticeShown { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile));
                if (settings != null)
                {
                    settings.Hops = Math.Clamp(settings.Hops, TorService.MinHops, TorService.MaxHops);
                    if (settings.SocksPort is < 1 or > 65535) settings.SocksPort = 9050;
                    return settings;
                }
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            AppPaths.Ensure();
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
        }
    }
}
