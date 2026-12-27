using System.Windows;
using TorControl.Services;
using TorControl.ViewModels;
using Wpf.Ui.Appearance;

namespace TorControl;

public partial class App : Application
{
    private static readonly string MutexName = @"Local\TorControl.SingleInstance" + AppPaths.InstanceSuffix;
    private static readonly string ShowEventName = @"Local\TorControl.Show" + AppPaths.InstanceSuffix;

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showRegistration;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private MainViewModel? _viewModel;

    protected override async void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                AllowSetForegroundWindow(-1);
                using var existing = EventWaitHandle.OpenExisting(ShowEventName);
                existing.Set();
            }
            catch
            {
            }
            Shutdown();
            return;
        }

        base.OnStartup(e);
        AppPaths.Ensure();
        ApplicationThemeManager.Apply(ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.None, false);
        var accent = System.Windows.Media.Color.FromRgb(245, 245, 245);
        ApplicationAccentColorManager.Apply(accent, accent, accent, accent);

        _viewModel = new MainViewModel();
        _window = new MainWindow(_viewModel);

        _tray = new TrayIcon(BuildTrayPalette());
        _tray.Clicked += _ => _window.Toggle();
        _tray.OpenRequested += () => _window.ShowPopup();
        _tray.ToggleRequested += () => _viewModel.ToggleConnectionCommand.Execute(null);
        _tray.ExitRequested += Shutdown;
        _viewModel.TorStatusChanged += (status, message) => _tray.Update(status, message);

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _window.ShowPopup()), null, Timeout.Infinite, false);

        await _viewModel.InitializeAsync();
    }

    private TrayPalette BuildTrayPalette()
    {
        var background = ResolveColor("ApplicationBackgroundColor", System.Windows.Media.Color.FromRgb(5, 5, 5));
        var surface = Blend(ResolveColor("CardBackgroundFillColorDefault", System.Windows.Media.Color.FromArgb(13, 255, 255, 255)), background);
        var hover = Blend(ResolveColor("SubtleFillColorSecondary", System.Windows.Media.Color.FromArgb(15, 255, 255, 255)), surface);
        var border = Blend(ResolveColor("ControlStrokeColorDefault", System.Windows.Media.Color.FromArgb(18, 255, 255, 255)), surface);
        var text = Blend(ResolveColor("TextFillColorPrimary", System.Windows.Media.Colors.White), surface);
        return new TrayPalette(ToDrawing(surface), ToDrawing(hover), ToDrawing(border), ToDrawing(text));
    }

    private System.Windows.Media.Color ResolveColor(string key, System.Windows.Media.Color fallback) =>
        TryFindResource(key) switch
        {
            System.Windows.Media.Color color => color,
            System.Windows.Media.SolidColorBrush brush => brush.Color,
            _ => fallback
        };

    private static System.Windows.Media.Color Blend(System.Windows.Media.Color top, System.Windows.Media.Color bottom)
    {
        var alpha = top.A / 255.0;
        byte Mix(byte a, byte b) => (byte)Math.Round(a * alpha + b * (1 - alpha));
        return System.Windows.Media.Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
    }

    private static System.Drawing.Color ToDrawing(System.Windows.Media.Color color) =>
        System.Drawing.Color.FromArgb(color.R, color.G, color.B);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.Shutdown();
        _tray?.Dispose();
        _showRegistration?.Unregister(null);
        _showEvent?.Dispose();
        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
        }
        base.OnExit(e);
    }
}
