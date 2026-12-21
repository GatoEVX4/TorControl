using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TorControl.Services;

namespace TorControl.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly Brush StoppedBrush = Freeze(new SolidColorBrush(Color.FromRgb(140, 140, 140)));
    private static readonly Brush StartingBrush = Freeze(new SolidColorBrush(Color.FromRgb(240, 200, 90)));
    private static readonly Brush RunningBrush = Freeze(new SolidColorBrush(Color.FromRgb(125, 220, 140)));
    private static readonly Brush ErrorBrush = Freeze(new SolidColorBrush(Color.FromRgb(240, 100, 100)));

    private readonly TorService _tor = new();
    private readonly FlagService _flags = new();
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly bool _initialized;
    private CancellationTokenSource? _portDebounce;
    private CancellationTokenSource? _hopsDebounce;

    public MainViewModel()
    {
        _dispatcher = Application.Current.Dispatcher;
        _settings = AppSettings.Load();

        _socksPort = _settings.SocksPort;
        _hops = _settings.Hops;
        _autoConnect = _settings.AutoConnect;
        _keepOpen = _settings.KeepOpen;
        _hideNodeAddresses = _settings.HideNodeAddresses;

        for (var value = TorService.MinHops; value <= TorService.MaxHops; value++)
            HopOptions.Add(new HopOption(value) { IsSelected = value == CurrentHops });
        _startWithWindows = StartupManager.IsEnabled;

        _tor.StatusChanged += (status, message) => _dispatcher.BeginInvoke(() => OnTorStatus(status, message));
        _tor.BootstrapChanged += progress => _dispatcher.BeginInvoke(() => Bootstrap = progress);
        _tor.CircuitChanged += hops => _dispatcher.BeginInvoke(() => OnCircuit(hops));
        _tor.CircuitLoadingChanged += loading => _dispatcher.BeginInvoke(() => IsCircuitLoading = loading);
        _tor.OnionCircuitChanged += (host, hops) => _dispatcher.BeginInvoke(() => OnOnionCircuit(host, hops));
        _tor.OnionLoadingChanged += loading => _dispatcher.BeginInvoke(() => IsOnionLoading = loading);
        _tor.OnionSitesChanged += () => _dispatcher.BeginInvoke(SyncOnionSites);
        SyncOnionSites();
        _initialized = true;
    }

    public event Action<TorStatus, string>? TorStatusChanged;

    public ObservableCollection<NodeItem> Nodes { get; } = new();
    public ObservableCollection<HopOption> HopOptions { get; } = new();
    public ObservableCollection<NodeItem> OnionNodes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClearnetTab))]
    private bool _isOnionTab;

    public bool IsClearnetTab => !IsOnionTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOnionCircuit), nameof(NoOnionCircuit))]
    private string? _onionHost;

    public bool HasOnionCircuit => OnionNodes.Count > 0;
    public bool NoOnionCircuit => OnionNodes.Count == 0;

    [RelayCommand]
    private void ShowClearnetTab() => IsOnionTab = false;

    [RelayCommand]
    private void ShowOnionTab() => IsOnionTab = true;

    public int MinHops => TorService.MinHops;
    public int MaxHops => TorService.MaxHops;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsBusy), nameof(IsInstalling), nameof(StatusBrush), nameof(ConnectText), nameof(HasNodes), nameof(ShowEmptyHint), nameof(ShowProgress), nameof(ProgressIndeterminate))]
    private TorStatus _status = TorStatus.Stopped;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgress), nameof(ProgressIndeterminate))]
    private bool _isCircuitLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCircuitNote))]
    private string? _circuitNote;

    public bool HasCircuitNote => !string.IsNullOrEmpty(CircuitNote);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgress), nameof(ProgressIndeterminate))]
    private bool _isOnionLoading;

    public bool ShowProgress => IsBusy || (IsRunning && (IsCircuitLoading || IsOnionLoading));
    public bool ProgressIndeterminate => IsInstalling || !IsBusy;

    [ObservableProperty]
    private string _statusText = "Disconnected";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressFraction))]
    private int _bootstrap;

    public double ProgressFraction => Math.Clamp(Bootstrap / 100.0, 0, 1);

    [ObservableProperty]
    private double? _socksPort;

    [ObservableProperty]
    private double? _hops;

    public event Action? OnionNoticeRequested;

    [ObservableProperty]
    private bool _autoConnect;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _keepOpen;

    [ObservableProperty]
    private bool _hideNodeAddresses;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private bool _isActionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    [ObservableProperty]
    private string _footer = "Tor not installed";

    public bool IsRunning => Status == TorStatus.Running;
    public bool IsInstalling => Status == TorStatus.Installing;
    public bool IsBusy => Status is TorStatus.Installing or TorStatus.Starting;
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasNodes => Nodes.Count > 0;
    public bool ShowEmptyHint => Nodes.Count == 0;
    public string ConnectText => Status switch
    {
        TorStatus.Installing or TorStatus.Starting => "Cancel",
        TorStatus.Running => "Disconnect",
        _ => "Connect"
    };

    public Brush StatusBrush => Status switch
    {
        TorStatus.Running => RunningBrush,
        TorStatus.Starting or TorStatus.Installing => StartingBrush,
        TorStatus.Error => ErrorBrush,
        _ => StoppedBrush
    };

    private int CurrentPort => (int)Math.Clamp(SocksPort ?? _settings.SocksPort, 1, 65535);
    private int CurrentHops => (int)Math.Clamp(Hops ?? _settings.Hops, TorService.MinHops, TorService.MaxHops);

    public async Task InitializeAsync()
    {
        StartupManager.RefreshPath();
        UpdateFooter();
        if (AutoConnect) await ConnectAsync();
    }

    public void Shutdown() => _tor.KillNow();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleConnectionAsync()
    {
        if (Status is TorStatus.Stopped or TorStatus.Error)
            await ConnectAsync();
        else
            await Task.Run(_tor.StopAsync);
    }

    [RelayCommand]
    private async Task NewCircuitAsync()
    {
        try
        {
            ErrorMessage = null;
            await _tor.NewCircuitAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SelectHops(int value)
    {
        Hops = value;
        if (value == TorService.DefaultHops || _settings.OnionNoticeShown) return;
        _settings.OnionNoticeShown = true;
        _settings.Save();
        OnionNoticeRequested?.Invoke();
    }

    public ObservableCollection<OnionSiteItem> OnionSites { get; } = new();

    public bool HasOnionSites => OnionSites.Count > 0;
    public bool NoOnionSites => OnionSites.Count == 0;

    [ObservableProperty]
    private bool _isSitesOpen;

    [ObservableProperty]
    private string _newSiteName = string.Empty;

    [ObservableProperty]
    private double? _newSiteOnionPort = 80;

    [ObservableProperty]
    private double? _newSiteLocalPort = 8080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSiteError))]
    private string? _siteError;

    public bool HasSiteError => !string.IsNullOrEmpty(SiteError);

    private string? _newSiteKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSiteKey), nameof(NewSiteKeyLabel))]
    private string? _newSiteKeyFile;

    public bool HasSiteKey => NewSiteKeyFile != null;
    public string NewSiteKeyLabel => NewSiteKeyFile ?? "A new one is generated";

    public void LoadSiteKey(string path)
    {
        try
        {
            SiteError = null;
            _newSiteKey = OnionSiteStore.ParseKeyFile(path);
            NewSiteKeyFile = System.IO.Path.GetFileName(path);
        }
        catch (Exception ex)
        {
            SiteError = ex is InvalidOperationException ? ex.Message : "Could not read the key file: " + ex.Message;
        }
    }

    [RelayCommand]
    private void ClearSiteKey()
    {
        _newSiteKey = null;
        NewSiteKeyFile = null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSiteListMode))]
    private bool _isAddingSite;

    public bool IsSiteListMode => !IsAddingSite;

    [RelayCommand]
    private void OpenSites()
    {
        SiteError = null;
        IsAddingSite = OnionSites.Count == 0;
        IsSitesOpen = true;
    }

    [RelayCommand]
    private void ShowAddSite()
    {
        SiteError = null;
        IsAddingSite = true;
    }

    [RelayCommand]
    private void CancelAddSite()
    {
        SiteError = null;
        IsAddingSite = false;
    }

    [RelayCommand]
    private void CloseSites() => IsSitesOpen = false;

    [RelayCommand]
    private async Task AddSiteAsync()
    {
        try
        {
            SiteError = null;
            if (NewSiteOnionPort is null || NewSiteLocalPort is null)
                throw new InvalidOperationException("Enter both ports.");
            var name = NewSiteName;
            var onionPort = (int)NewSiteOnionPort.Value;
            var localPort = (int)NewSiteLocalPort.Value;
            var key = _newSiteKey;
            await Task.Run(() => _tor.AddOnionSiteAsync(name, onionPort, localPort, key));
            NewSiteName = string.Empty;
            ClearSiteKey();
            IsAddingSite = false;
        }
        catch (Exception ex)
        {
            SiteError = ex.Message;
        }
    }

    [RelayCommand]
    private async Task CopySiteAddressAsync(OnionSiteItem? item)
    {
        if (item?.FullAddress == null) return;
        try
        {
            Clipboard.SetText(item.FullAddress);
        }
        catch
        {
            return;
        }
        item.Copied = true;
        await Task.Delay(1500);
        item.Copied = false;
    }

    public async Task RemoveSiteAsync(OnionSiteItem item)
    {
        try
        {
            SiteError = null;
            await Task.Run(() => _tor.RemoveOnionSiteAsync(item.Id));
        }
        catch (Exception ex)
        {
            SiteError = ex.Message;
        }
    }

    private async void OnSiteEnabledChanged(OnionSiteItem item, bool enabled)
    {
        try
        {
            SiteError = null;
            await Task.Run(() => _tor.SetOnionSiteEnabledAsync(item.Id, enabled));
        }
        catch (Exception ex)
        {
            SiteError = ex.Message;
            SyncOnionSites();
        }
    }

    private void SyncOnionSites()
    {
        var sites = _tor.GetOnionSites();
        for (var i = OnionSites.Count - 1; i >= 0; i--)
        {
            if (sites.All(s => s.Id != OnionSites[i].Id)) OnionSites.RemoveAt(i);
        }
        foreach (var site in sites)
        {
            var item = OnionSites.FirstOrDefault(s => s.Id == site.Id);
            if (item != null)
                item.Update(site);
            else
                OnionSites.Add(new OnionSiteItem(site, OnSiteEnabledChanged));
        }
        OnPropertyChanged(nameof(HasOnionSites));
        OnPropertyChanged(nameof(NoOnionSites));
    }

    [RelayCommand]
    private void OpenSettings() => IsSettingsOpen = true;

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    public async Task DeleteAllDataAsync()
    {
        try
        {
            await Task.Run(_tor.StopAsync);
            try { StartupManager.SetEnabled(false); } catch { }
            await AppPaths.DeleteAllAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Some files could not be deleted:\n{ex.Message}\n\nFolder: {AppPaths.Root}", "Tor Control");
        }
        Application.Current.Shutdown();
    }

    [RelayCommand]
    private void Exit() => Application.Current.Shutdown();

    private async Task ConnectAsync()
    {
        ErrorMessage = null;
        await Task.Run(() => _tor.StartAsync(CurrentPort, CurrentHops));
    }

    private void OnTorStatus(TorStatus status, string message)
    {
        Status = status;
        StatusText = status == TorStatus.Error ? "Error" : message;
        if (status == TorStatus.Error) ErrorMessage = message;
        if (status == TorStatus.Running) ErrorMessage = null;
        UpdateFooter();
        TorStatusChanged?.Invoke(status, status == TorStatus.Error ? "Error" : message);
    }

    private void UpdateFooter()
    {
        var installed = TorInstaller.FindInstalled() != null;
        Footer = _tor.TorVersion != null ? $"Tor {_tor.TorVersion}" : installed ? "Tor installed" : "Tor will be downloaded on first connect";
    }

    private void OnCircuit(IReadOnlyList<CircuitHop> hops)
    {
        CircuitNote = hops.Count > 0 && !_tor.UsesCustomCircuits && hops.Count != CurrentHops
            ? $"Tor extended a prebuilt circuit to {hops.Count} relays. It picks these on its own when 3 nodes are selected."
            : null;

        if (!FillNodes(Nodes, hops)) return;
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(ShowEmptyHint));
    }

    private void OnOnionCircuit(string? host, IReadOnlyList<CircuitHop> hops)
    {
        OnionHost = hops.Count > 0 ? host : null;
        FillNodes(OnionNodes, hops);
        OnPropertyChanged(nameof(HasOnionCircuit));
        OnPropertyChanged(nameof(NoOnionCircuit));
    }

    private bool FillNodes(ObservableCollection<NodeItem> target, IReadOnlyList<CircuitHop> hops)
    {
        if (target.Select(n => n.Fingerprint).SequenceEqual(hops.Select(h => h.Fingerprint))) return false;

        target.Clear();
        foreach (var hop in hops)
        {
            var item = new NodeItem(hop.Fingerprint, hop.Nickname, hop.Address, hop.CountryCode, hop.Role)
            {
                HideAddress = HideNodeAddresses
            };
            target.Add(item);
            _ = LoadFlagAsync(item);
        }
        return true;
    }

    private async Task LoadFlagAsync(NodeItem item)
    {
        var path = await _flags.GetFlagAsync(item.CountryCode, _tor.SocksPort);
        if (path == null) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            item.Flag = image;
        }
        catch
        {
        }
    }

    partial void OnSocksPortChanged(double? value)
    {
        if (!_initialized || value is null) return;
        var port = (int)value.Value;
        if (port is < 1 or > 65535) return;

        _portDebounce?.Cancel();
        var cts = _portDebounce = new CancellationTokenSource();
        _ = Debounce(cts.Token, 600, async () =>
        {
            try
            {
                ErrorMessage = null;
                await _tor.SetSocksPortAsync(port);
                _settings.SocksPort = port;
                _settings.Save();
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
            }
        });
    }

    partial void OnHopsChanged(double? value)
    {
        if (!_initialized || value is null) return;
        var hops = (int)Math.Clamp(value.Value, TorService.MinHops, TorService.MaxHops);
        foreach (var option in HopOptions) option.IsSelected = option.Value == hops;

        _hopsDebounce?.Cancel();
        var cts = _hopsDebounce = new CancellationTokenSource();
        _ = Debounce(cts.Token, 250, async () =>
        {
            _settings.Hops = hops;
            _settings.Save();
            try
            {
                ErrorMessage = null;
                await Task.Run(() => _tor.SetHopsAsync(hops));
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
            }
        });
    }

    partial void OnAutoConnectChanged(bool value)
    {
        if (!_initialized) return;
        _settings.AutoConnect = value;
        _settings.Save();
    }

    partial void OnHideNodeAddressesChanged(bool value)
    {
        foreach (var node in Nodes.Concat(OnionNodes)) node.HideAddress = value;
        if (!_initialized) return;
        _settings.HideNodeAddresses = value;
        _settings.Save();
    }

    partial void OnKeepOpenChanged(bool value)
    {
        if (!_initialized) return;
        _settings.KeepOpen = value;
        _settings.Save();
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (!_initialized) return;
        try
        {
            StartupManager.SetEnabled(value);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private static async Task Debounce(CancellationToken ct, int delayMs, Func<Task> action)
    {
        try
        {
            await Task.Delay(delayMs, ct);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        await action();
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
