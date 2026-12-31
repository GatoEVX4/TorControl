using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TorControl.Controls;
using TorControl.Services;

namespace TorControl.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly IBrush StoppedBrush = new SolidColorBrush(Color.FromRgb(140, 140, 140)).ToImmutable();
    private static readonly IBrush StartingBrush = new SolidColorBrush(Color.FromRgb(240, 200, 90)).ToImmutable();
    private static readonly IBrush RunningBrush = new SolidColorBrush(Color.FromRgb(125, 220, 140)).ToImmutable();
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.FromRgb(240, 100, 100)).ToImmutable();

    private readonly TorService _tor = new();
    private readonly FlagService _flags = new();
    private readonly AppSettings _settings;
    private readonly bool _initialized;
    private CancellationTokenSource? _portDebounce;
    private CancellationTokenSource? _hopsDebounce;

    public MainViewModel()
    {
        _settings = AppSettings.Load();

        _socksPort = _settings.SocksPort;
        _hops = _settings.Hops;
        _autoConnect = _settings.AutoConnect;
        _keepOpen = _settings.KeepOpen;
        _hideNodeAddresses = _settings.HideNodeAddresses;

        for (var value = TorService.MinHops; value <= TorService.MaxHops; value++)
            HopOptions.Add(new HopOption(value) { IsSelected = value == CurrentHops });
        _startWithWindows = StartupManager.IsEnabled;

        _tor.StatusChanged += (status, message) => Dispatcher.UIThread.Post(() => OnTorStatus(status, message));
        _tor.BootstrapChanged += progress => Dispatcher.UIThread.Post(() => Bootstrap = progress);
        _tor.CircuitChanged += hops => Dispatcher.UIThread.Post(() => OnCircuit(hops));
        _tor.CircuitLoadingChanged += loading => Dispatcher.UIThread.Post(() => IsCircuitLoading = loading);
        _tor.OnionCircuitChanged += (host, hops) => Dispatcher.UIThread.Post(() => OnOnionCircuit(host, hops));
        _tor.OnionLoadingChanged += loading => Dispatcher.UIThread.Post(() => IsOnionLoading = loading);
        _tor.OnionSitesChanged += () => Dispatcher.UIThread.Post(SyncOnionSites);
        _tor.BandwidthChanged += (read, written) => Dispatcher.UIThread.Post(() => OnBandwidth(read, written));
        _tor.ExitCountriesChanged += countries => Dispatcher.UIThread.Post(() => OnExitCountries(countries));

        _selectedBridge = BridgeOptions.FirstOrDefault(o => o.Id == _settings.BridgeMode) ?? BridgeOptions[0];
        _customBridges = _settings.CustomBridges;
        ExitCountryOptions.Add(AnyExitCountry);
        if (_settings.ExitCountry.Length > 0)
            ExitCountryOptions.Add(new ExitCountryOption(_settings.ExitCountry, NodeItem.ResolveCountryName(_settings.ExitCountry)));
        _selectedExitCountry = ExitCountryOptions[^1];
        SyncOnionSites();
        _initialized = true;
    }

    public event Action<TorStatus, string>? TorStatusChanged;

    private static readonly ExitCountryOption AnyExitCountry = new(string.Empty, "Any country");
    private bool _updatingExitCountries;

    public IReadOnlyList<BridgeOption> BridgeOptions { get; } = new[]
    {
        new BridgeOption(BridgeConfig.None, "Off"),
        new BridgeOption(BridgeConfig.Obfs4, "obfs4"),
        new BridgeOption(BridgeConfig.Snowflake, "Snowflake"),
        new BridgeOption(BridgeConfig.Custom, "Custom")
    };

    public ObservableCollection<ExitCountryOption> ExitCountryOptions { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomBridge))]
    private BridgeOption _selectedBridge;

    [ObservableProperty]
    private string _customBridges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBridgeError))]
    private string? _bridgeError;

    [ObservableProperty]
    private ExitCountryOption? _selectedExitCountry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestMessage))]
    private string? _testMessage;

    [ObservableProperty]
    private bool _testOk = true;

    [ObservableProperty]
    private bool _isTesting;

    public bool IsCustomBridge => SelectedBridge?.Id == BridgeConfig.Custom;
    public bool HasBridgeError => !string.IsNullOrEmpty(BridgeError);
    public bool HasTestMessage => !string.IsNullOrEmpty(TestMessage);

    partial void OnSelectedBridgeChanged(BridgeOption value)
    {
        if (!_initialized || value == null) return;
        BridgeError = null;
        if (value.Id == BridgeConfig.Custom)
        {
            try
            {
                BridgeConfig.ParseCustom(CustomBridges);
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }
        _ = ApplyBridgesAsync(false);
    }

    [RelayCommand]
    private async Task ApplyCustomBridgesAsync()
    {
        try
        {
            BridgeConfig.ParseCustom(CustomBridges);
        }
        catch (InvalidOperationException ex)
        {
            BridgeError = ex.Message;
            return;
        }
        BridgeError = null;
        await ApplyBridgesAsync(true);
    }

    private readonly SemaphoreSlim _bridgeGate = new(1, 1);
    private Task? _connectTask;

    private async Task ApplyBridgesAsync(bool force)
    {
        await _bridgeGate.WaitAsync();
        try
        {
            var mode = SelectedBridge?.Id ?? BridgeConfig.None;
            var unchanged = _settings.BridgeMode == mode
                && (mode != BridgeConfig.Custom || _settings.CustomBridges == CustomBridges);
            if (unchanged && !force) return;

            _settings.BridgeMode = mode;
            _settings.CustomBridges = CustomBridges;
            _settings.Save();
            if (unchanged || Status is TorStatus.Stopped or TorStatus.Error) return;
            await Task.Run(_tor.StopAsync);
            try { await (_connectTask ?? Task.CompletedTask); } catch { }
            _ = ConnectAsync();
        }
        finally
        {
            _bridgeGate.Release();
        }
    }

    private void OnExitCountries(IReadOnlyList<ExitCountry> countries)
    {
        var selected = SelectedExitCountry?.Code ?? _settings.ExitCountry;
        var options = countries
            .Select(c => (c.Code, Name: NodeItem.ResolveCountryName(c.Code), c.Relays))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ExitCountryOption(c.Code, $"{c.Name} ({c.Relays})"))
            .ToList();
        if (selected.Length > 0 && options.All(o => o.Code != selected))
            options.Add(new ExitCountryOption(selected, $"{NodeItem.ResolveCountryName(selected)} (no exits)"));

        _updatingExitCountries = true;
        try
        {
            ExitCountryOptions.Clear();
            ExitCountryOptions.Add(AnyExitCountry);
            foreach (var option in options) ExitCountryOptions.Add(option);
            SelectedExitCountry = ExitCountryOptions.FirstOrDefault(o => o.Code == selected) ?? AnyExitCountry;
        }
        finally
        {
            _updatingExitCountries = false;
        }
    }

    partial void OnSelectedExitCountryChanged(ExitCountryOption? value)
    {
        if (!_initialized || _updatingExitCountries || value == null) return;
        if (value.Code == _settings.ExitCountry) return;
        _settings.ExitCountry = value.Code;
        _settings.Save();
        _ = ApplyExitCountryAsync(value.Code);
    }

    private async Task ApplyExitCountryAsync(string code)
    {
        try
        {
            ErrorMessage = null;
            await Task.Run(() => _tor.SetExitCountryAsync(code));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (!IsRunning || IsTesting) return;
        IsTesting = true;
        TestOk = true;
        TestMessage = "Checking the connection through Tor…";
        try
        {
            var port = _tor.SocksPort;
            var result = await Task.Run(() => ConnectionTester.RunAsync(port));
            TestOk = result.IsTor;
            TestMessage = result.IsTor
                ? $"Tor is working. Exit IP {result.Address} · {result.Milliseconds} ms"
                : $"The proxy answered, but the traffic did not leave through Tor (IP {result.Address}).";
        }
        catch (Exception ex)
        {
            TestOk = false;
            TestMessage = "The test failed: " + (ex is TaskCanceledException ? "the request timed out." : ex.Message);
        }
        finally
        {
            IsTesting = false;
        }

        var shown = TestMessage;
        await Task.Delay(12000);
        if (TestMessage == shown) TestMessage = null;
    }

    public void ExportSiteKey(OnionSiteItem item, string path)
    {
        try
        {
            SiteError = null;
            System.IO.File.WriteAllBytes(path, _tor.ExportOnionSiteKey(item.Id));
        }
        catch (Exception ex)
        {
            SiteError = ex is InvalidOperationException ? ex.Message : "Could not export the key: " + ex.Message;
        }
    }

    public ObservableCollection<NodeItem> Nodes { get; } = new();
    public ObservableCollection<HopOption> HopOptions { get; } = new();
    public ObservableCollection<NodeItem> OnionNodes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClearnetTab), nameof(MapNodes))]
    private bool _isOnionTab;

    public IReadOnlyList<MapNode> MapNodes =>
        (IsOnionTab ? OnionNodes : Nodes).Select(n => new MapNode(n.CountryCode, n.Fingerprint)).ToList();

    private readonly List<TrafficSample> _traffic = new();
    private long _sessionDownload;
    private long _sessionUpload;

    [ObservableProperty]
    private IReadOnlyList<TrafficSample> _trafficSamples = Array.Empty<TrafficSample>();

    [ObservableProperty]
    private string _downloadRate = FormatRate(0);

    [ObservableProperty]
    private string _uploadRate = FormatRate(0);

    [ObservableProperty]
    private string _sessionTraffic = FormatBytes(0);

    private void OnBandwidth(long download, long upload)
    {
        if (!IsRunning) return;
        _traffic.Add(new TrafficSample(download, upload));
        if (_traffic.Count > TrafficGraph.Capacity) _traffic.RemoveAt(0);
        _sessionDownload += download;
        _sessionUpload += upload;

        TrafficSamples = _traffic.ToArray();
        DownloadRate = FormatRate(download);
        UploadRate = FormatRate(upload);
        SessionTraffic = FormatBytes(_sessionDownload + _sessionUpload);
    }

    private void ResetTraffic()
    {
        _traffic.Clear();
        _sessionDownload = 0;
        _sessionUpload = 0;
        TrafficSamples = Array.Empty<TrafficSample>();
        DownloadRate = FormatRate(0);
        UploadRate = FormatRate(0);
        SessionTraffic = FormatBytes(0);
    }

    private static string FormatRate(long bytesPerSecond) => FormatBytes(bytesPerSecond) + "/s";

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var number = value.ToString(unit == 0 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture);
        return $"{number} {units[unit]}";
    }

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
    private decimal? _socksPort;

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

    public IBrush StatusBrush => Status switch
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
    private decimal? _newSiteOnionPort = 80;

    [ObservableProperty]
    private decimal? _newSiteLocalPort = 8080;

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
        if (CopyText == null) return;
        try
        {
            await CopyText(item.FullAddress);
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

    private async void OnSiteRenamed(OnionSiteItem item, string name)
    {
        try
        {
            SiteError = null;
            await Task.Run(() => _tor.RenameOnionSiteAsync(item.Id, name));
        }
        catch (Exception ex)
        {
            SiteError = ex.Message;
        }
        SyncOnionSites();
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
                OnionSites.Add(new OnionSiteItem(site, OnSiteEnabledChanged, OnSiteRenamed));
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
            if (ShowMessage != null)
                await ShowMessage("Tor Control", $"Some files could not be deleted:\n{ex.Message}\n\nFolder: {AppPaths.Root}");
        }
        ExitRequested?.Invoke();
    }

    public event Action? ExitRequested;

    public Func<string, Task>? CopyText { get; set; }

    public Func<string, string, Task>? ShowMessage { get; set; }

    [RelayCommand]
    private void Exit() => ExitRequested?.Invoke();

    private async Task ConnectAsync()
    {
        ErrorMessage = null;
        _tor.Configure(_settings.BridgeMode, _settings.CustomBridges, _settings.ExitCountry);
        var port = CurrentPort;
        var hops = CurrentHops;
        var connect = _connectTask = Task.Run(() => _tor.StartAsync(port, hops));
        await connect;
    }

    private void OnTorStatus(TorStatus status, string message)
    {
        Status = status;
        StatusText = status == TorStatus.Error ? "Error" : message;
        if (status == TorStatus.Error) ErrorMessage = message;
        if (status == TorStatus.Running) ErrorMessage = null;
        if (status == TorStatus.Starting && _traffic.Count + _sessionDownload + _sessionUpload > 0) ResetTraffic();
        if (status != TorStatus.Running && !IsTesting) TestMessage = null;
        if (status is TorStatus.Stopped or TorStatus.Error)
        {
            _traffic.Clear();
            TrafficSamples = Array.Empty<TrafficSample>();
            DownloadRate = FormatRate(0);
            UploadRate = FormatRate(0);
        }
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
        CircuitNote = hops.Count == 0 ? null
            : _tor.UsesBridges && CurrentHops != TorService.DefaultHops
                ? "Bridges are on, so Tor builds its own 3-relay circuits."
            : !_tor.UsesCustomCircuits && hops.Count != CurrentHops
                ? $"Tor extended a prebuilt circuit to {hops.Count} relays. It picks these on its own when 3 nodes are selected."
            : null;

        if (!FillNodes(Nodes, hops)) return;
        OnPropertyChanged(nameof(MapNodes));
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(ShowEmptyHint));
    }

    private void OnOnionCircuit(string? host, IReadOnlyList<CircuitHop> hops)
    {
        OnionHost = hops.Count > 0 ? host : null;
        if (FillNodes(OnionNodes, hops)) OnPropertyChanged(nameof(MapNodes));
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
            item.Flag = new Bitmap(path);
        }
        catch
        {
        }
    }

    partial void OnSocksPortChanged(decimal? value)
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
}
