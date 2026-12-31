using System.IO.Pipes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TorControl.Services;
using TorControl.ViewModels;

namespace TorControl;

public partial class App : Application
{
    private readonly Dictionary<TorStatus, WindowIcon> _icons = new();
    private readonly CancellationTokenSource _lifetime = new();
    private TrayIcon? _tray;
    private NativeMenuItem? _toggleItem;
    private MainWindow? _window;
    private MainViewModel? _viewModel;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override async void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

        AppPaths.Ensure();
        _viewModel = new MainViewModel();
        _window = new MainWindow(_viewModel) { Icon = CreateIcon(Color.FromRgb(245, 245, 245)) };

        var openItem = new NativeMenuItem("Open");
        openItem.Click += (_, _) => _window.ShowPopup();
        _toggleItem = new NativeMenuItem("Connect");
        _toggleItem.Click += (_, _) => _viewModel.ToggleConnectionCommand.Execute(null);
        var exitItem = new NativeMenuItem("Exit");
        exitItem.Click += (_, _) => desktop.Shutdown();

        _tray = new TrayIcon
        {
            Icon = GetIcon(TorStatus.Stopped),
            ToolTipText = "Tor Control",
            Menu = new NativeMenu { openItem, _toggleItem, new NativeMenuItemSeparator(), exitItem }
        };
        _tray.Clicked += (_, _) => _window.Toggle();
        TrayIcon.SetIcons(this, new TrayIcons { _tray });

        _viewModel.TorStatusChanged += OnTorStatus;
        _viewModel.ExitRequested += () => desktop.Shutdown();
        desktop.Exit += (_, _) =>
        {
            _lifetime.Cancel();
            _viewModel.Shutdown();
            _tray?.Dispose();
        };

        _ = Task.Run(() => ListenForShowRequestsAsync(_lifetime.Token));
        await _viewModel.InitializeAsync();
    }

    private void OnTorStatus(TorStatus status, string message)
    {
        if (_tray == null || _toggleItem == null) return;
        _tray.Icon = GetIcon(status);
        var text = $"Tor Control · {message}";
        _tray.ToolTipText = text.Length > 63 ? text[..63] : text;
        _toggleItem.Header = status is TorStatus.Stopped or TorStatus.Error ? "Connect" : "Disconnect";
    }

    private async Task ListenForShowRequestsAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { System.IO.File.Delete(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CoreFxPipe_" + Program.ShowPipeName)); } catch { }
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    Program.ShowPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => _window?.ShowPopup());
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Write("Show request listener failed: " + ex.Message);
                try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { return; }
            }
        }
    }

    private WindowIcon GetIcon(TorStatus status)
    {
        if (_icons.TryGetValue(status, out var icon)) return icon;
        var color = status switch
        {
            TorStatus.Running => Color.FromRgb(125, 220, 140),
            TorStatus.Starting or TorStatus.Installing => Color.FromRgb(240, 200, 90),
            TorStatus.Error => Color.FromRgb(240, 100, 100),
            _ => Color.FromRgb(170, 170, 170)
        };
        return _icons[status] = CreateIcon(color);
    }

    private static WindowIcon CreateIcon(Color color)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var brush = new SolidColorBrush(color);
            var pen = new Pen(brush, 2.6);
            context.DrawEllipse(null, pen, new Point(16, 16), 13.5, 13.5);
            context.DrawEllipse(null, pen, new Point(16, 16), 8, 8);
            context.DrawEllipse(brush, null, new Point(16, 16), 3.5, 3.5);
        }
        return new WindowIcon(bitmap);
    }
}
