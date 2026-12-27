using Microsoft.Win32;

namespace TorControl.Services;

public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TorControl";
    public const string TrayArgument = "--tray";

    private static string Command => $"\"{Environment.ProcessPath}\" {TrayArgument}";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (enabled)
            key.SetValue(ValueName, Command);
        else if (key.GetValue(ValueName) != null)
            key.DeleteValue(ValueName, false);
    }

    public static void RefreshPath()
    {
        if (AppPaths.InstanceSuffix.Length > 0) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(ValueName) is string current && current != Command)
                key.SetValue(ValueName, Command);
        }
        catch (Exception ex)
        {
            AppLog.Write("Could not refresh the startup entry: " + ex.Message);
        }
    }
}
