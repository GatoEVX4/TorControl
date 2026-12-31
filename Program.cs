using System.IO.Pipes;
using Avalonia;
using Avalonia.Controls;
using TorControl.Services;

namespace TorControl;

internal static class Program
{
    public static readonly string ShowPipeName = "TorControl.Show" + AppPaths.InstanceSuffix;
    private static readonly string MutexName = @"Local\TorControl.SingleInstance" + AppPaths.InstanceSuffix;

    [STAThread]
    public static int Main(string[] args)
    {
        using var mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            SignalRunningInstance();
            return 0;
        }

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new Win32PlatformOptions { OverlayPopups = true })
            .With(new X11PlatformOptions { OverlayPopups = true, EnableSessionManagement = false });

    private static void SignalRunningInstance()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ShowPipeName, PipeDirection.Out);
            pipe.Connect(2000);
            pipe.WriteByte(1);
        }
        catch
        {
        }
    }
}
