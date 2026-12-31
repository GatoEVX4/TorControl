using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TorControl.Services;

public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TorControl";
    public const string TrayArgument = "--tray";

    private static string Command => $"\"{Environment.ProcessPath}\" {TrayArgument}";

    private static string DesktopFile => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config
            ? config
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "autostart", "torcontrol.desktop");

    private static string DesktopEntry =>
        "[Desktop Entry]\nType=Application\nName=Tor Control\n" +
        $"Exec={Command}\nX-GNOME-Autostart-enabled=true\nTerminal=false\n";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                return OperatingSystem.IsWindows() ? ReadRegistry() != null : File.Exists(DesktopFile);
            }
            catch
            {
                return false;
            }
        }
    }

    public static void SetEnabled(bool enabled)
    {
        if (OperatingSystem.IsWindows())
        {
            WriteRegistry(enabled ? Command : null);
            return;
        }

        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!);
            File.WriteAllText(DesktopFile, DesktopEntry);
        }
        else if (File.Exists(DesktopFile))
        {
            File.Delete(DesktopFile);
        }
    }

    public static void RefreshPath()
    {
        if (AppPaths.InstanceSuffix.Length > 0) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (ReadRegistry() is { } current && current != Command) WriteRegistry(Command);
            }
            else if (File.Exists(DesktopFile) && File.ReadAllText(DesktopFile) != DesktopEntry)
            {
                File.WriteAllText(DesktopFile, DesktopEntry);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Could not refresh the startup entry: " + ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteRegistry(string? command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (command != null)
            key.SetValue(ValueName, command);
        else if (key.GetValue(ValueName) != null)
            key.DeleteValue(ValueName, false);
    }
}
