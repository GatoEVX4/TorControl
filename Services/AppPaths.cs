using System.IO;

namespace TorControl.Services;

public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TorControl");

    public static string TorDir => Path.Combine(Root, "tor");
    public static string DataDir => Path.Combine(Root, "data");
    public static string FlagsDir => Path.Combine(Root, "flags");
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(FlagsDir);
    }
}
