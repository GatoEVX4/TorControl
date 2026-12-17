using System.IO;

namespace TorControl.Services;

public static class AppLog
{
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(AppPaths.Root, "app.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                AppPaths.Ensure();
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 512 * 1024) info.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }
}
