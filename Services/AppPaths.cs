using System.IO;

namespace TorControl.Services;

public static class AppPaths
{
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("TORCONTROL_HOME") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TorControl");

    public static string InstanceSuffix { get; } =
        Environment.GetEnvironmentVariable("TORCONTROL_HOME") is { Length: > 0 }
            ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Root.ToUpperInvariant())))[..12]
            : string.Empty;

    public static string TorDir => Path.Combine(Root, "tor");
    public static string DataDir => Path.Combine(Root, "data");
    public static string FlagsDir => Path.Combine(Root, "flags");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string OnionSitesFile => Path.Combine(Root, "onion-sites.json");

    public static bool Deleted { get; private set; }

    public static async Task DeleteAllAsync()
    {
        Deleted = true;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, true);
                return;
            }
            catch (Exception) when (attempt < 10)
            {
                await Task.Delay(500);
            }
        }
    }

    public static void Ensure()
    {
        if (Deleted) return;
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(FlagsDir);
    }
}
