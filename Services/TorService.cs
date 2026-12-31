using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TorControl.Services;

public enum TorStatus
{
    Stopped,
    Installing,
    Starting,
    Running,
    Error
}

public sealed record RelayInfo(string Fingerprint, string Nickname, string Address, HashSet<string> Flags, long Bandwidth)
{
    public string Subnet16
    {
        get
        {
            var parts = Address.Split('.');
            return parts.Length >= 2 ? parts[0] + "." + parts[1] : Address;
        }
    }
}

public sealed record ExitCountry(string Code, int Relays);

public sealed record CircuitHop(string Fingerprint, string Nickname, string Address, string CountryCode, string Role);

public sealed partial class TorService
{
    public const int MinHops = 2;
    public const int MaxHops = 8;
    public const int DefaultHops = 3;

    private readonly TorInstaller _installer = new();
    private readonly ConcurrentDictionary<string, string> _circuitStatus = new();
    private readonly ConcurrentDictionary<string, string> _circuitPurpose = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _circuitWaiters = new();
    private readonly ConcurrentDictionary<string, int> _streamAttempts = new();
    private readonly ConcurrentDictionary<string, (string Address, string Country)> _relayLookup = new();
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _lifecycleLock = new();

    private Process? _process;
    private TorControlClient? _control;
    private CancellationTokenSource? _cts;
    private List<RelayInfo>? _consensus;
    private DateTime _consensusLoadedAt;
    private string? _customCircuitId;
    private string? _displayedCircuitId;
    private volatile bool _displayedHasTraffic;
    private string? _lastError;
    private volatile bool _stopping;
    private int _hops = DefaultHops;

    public TorStatus Status { get; private set; } = TorStatus.Stopped;
    public string? TorVersion { get; private set; }
    public int SocksPort { get; private set; }

    public event Action<TorStatus, string>? StatusChanged;
    public event Action<int>? BootstrapChanged;
    public event Action<IReadOnlyList<CircuitHop>>? CircuitChanged;
    public event Action<bool>? CircuitLoadingChanged;
    public event Action<string?, IReadOnlyList<CircuitHop>>? OnionCircuitChanged;

    private volatile string? _onionCircuitId;
    private volatile string? _onionHost;
    private readonly ConcurrentDictionary<string, byte> _pendingOnionStreams = new();
    private bool _onionLoading;

    public event Action<bool>? OnionLoadingChanged;
    public event Action<long, long>? BandwidthChanged;

    private void TrackOnionStream(string[] parts)
    {
        var streamId = parts[1];
        var status = parts[2];
        var host = parts.Length > 4 ? parts[4].Split(':')[0] : string.Empty;

        if (status == "NEW" && host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
            _pendingOnionStreams[streamId] = 0;
        else if (status is "SUCCEEDED" or "FAILED" or "CLOSED")
            _pendingOnionStreams.TryRemove(streamId, out _);
        else
            return;

        UpdateOnionLoading();
    }

    private void UpdateOnionLoading()
    {
        var loading = !_pendingOnionStreams.IsEmpty;
        if (loading == _onionLoading) return;
        _onionLoading = loading;
        OnionLoadingChanged?.Invoke(loading);
    }

    public bool IsCircuitLoading { get; private set; }
    public bool UsesCustomCircuits => CustomMode;

    private void SetCircuitLoading(bool loading)
    {
        if (IsCircuitLoading == loading) return;
        IsCircuitLoading = loading;
        CircuitLoadingChanged?.Invoke(loading);
    }

    [GeneratedRegex(@"PROGRESS=(\d+)")]
    private static partial Regex ProgressRegex();

    [GeneratedRegex(@"\[(err|warn)\]\s*(.*)$")]
    private static partial Regex LogRegex();

    private bool CustomMode => _hops != DefaultHops && !_useBridges;

    private string _bridgeMode = BridgeConfig.None;
    private string _customBridges = string.Empty;
    private volatile bool _useBridges;
    private volatile string? _exitCountry;
    private readonly ConcurrentDictionary<string, string> _addressCountry = new();
    private readonly SemaphoreSlim _countryLock = new(1, 1);

    public bool UsesBridges => _useBridges;

    public event Action<IReadOnlyList<ExitCountry>>? ExitCountriesChanged;

    public static string? NormalizeCountry(string? code)
    {
        code = code?.Trim().ToLowerInvariant();
        return code is { Length: 2 } && code.All(c => c is >= 'a' and <= 'z') ? code : null;
    }

    public void Configure(string bridgeMode, string customBridges, string? exitCountry)
    {
        _bridgeMode = BridgeConfig.Normalize(bridgeMode);
        _customBridges = customBridges ?? string.Empty;
        _exitCountry = NormalizeCountry(exitCountry);
    }

    public async Task SetExitCountryAsync(string? code)
    {
        code = NormalizeCountry(code);
        if (code == _exitCountry) return;
        _exitCountry = code;

        var control = _control;
        if (Status != TorStatus.Running || control == null) return;

        var reply = code != null
            ? await control.SendAsync($"SETCONF ExitNodes={{{code}}} StrictNodes=1").ConfigureAwait(false)
            : await control.SendAsync("RESETCONF ExitNodes StrictNodes").ConfigureAwait(false);
        if (!reply.IsOk) throw new InvalidOperationException("Tor rejected the exit country: " + reply.Message);
        await NewCircuitAsync().ConfigureAwait(false);
    }

    private async Task LoadExitCountriesAsync(TorControlClient control, List<RelayInfo> relays)
    {
        await _countryLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var exits = relays.Where(IsUsableExit).ToList();
            var missing = exits.Select(r => r.Address).Where(a => !_addressCountry.ContainsKey(a)).Distinct().ToList();
            foreach (var chunk in missing.Chunk(150))
            {
                var reply = await control.SendAsync(
                    "GETINFO " + string.Join(' ', chunk.Select(a => "ip-to-country/" + a)), TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                foreach (var address in chunk)
                    _addressCountry[address] = reply.GetInfo("ip-to-country/" + address) ?? "??";
            }

            var countries = exits
                .Select(r => _addressCountry.TryGetValue(r.Address, out var country) ? country : "??")
                .Where(country => NormalizeCountry(country) != null)
                .GroupBy(country => country)
                .Select(group => new ExitCountry(group.Key, group.Count()))
                .OrderByDescending(country => country.Relays)
                .ToList();
            ExitCountriesChanged?.Invoke(countries);
        }
        finally
        {
            _countryLock.Release();
        }
    }

    private static bool IsUsableExit(RelayInfo relay) =>
        relay.Flags.Contains("Exit") && !relay.Flags.Contains("BadExit")
        && relay.Flags.Contains("Running") && relay.Flags.Contains("Valid");

    private static bool IsExitPurpose(string purpose) => purpose is "GENERAL" or "CONFLUX_LINKED";
    private volatile bool _controllerAttaches;

    public async Task StartAsync(int socksPort, int hops)
    {
        lock (_lifecycleLock)
        {
            if (Status is TorStatus.Installing or TorStatus.Starting or TorStatus.Running) return;
            _stopping = false;
            _cts = new CancellationTokenSource();
        }

        var ct = _cts.Token;
        SocksPort = socksPort;
        _hops = Math.Clamp(hops, MinHops, MaxHops);
        _lastError = null;

        try
        {
            SetStatus(TorStatus.Installing, "Checking Tor installation...");
            var paths = await _installer.EnsureInstalledAsync(
                new Progress<string>(message =>
                {
                    if (!ct.IsCancellationRequested) SetStatus(TorStatus.Installing, message);
                }), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            SetStatus(TorStatus.Starting, "Starting Tor...");
            BootstrapChanged?.Invoke(0);

            if (!PortHelper.IsFree(socksPort))
                throw new InvalidOperationException($"Port {socksPort} is already in use.");

            AppPaths.Ensure();
            var controlPort = PortHelper.GetFreePort();
            var cookiePath = Path.Combine(AppPaths.DataDir, "control_auth_cookie");
            if (File.Exists(cookiePath)) File.Delete(cookiePath);

            var extra = new StringBuilder(BridgeConfig.BuildTorrc(_bridgeMode, _customBridges, paths.TorExe));
            _useBridges = extra.Length > 0;
            if (_exitCountry is { } exitCountry)
            {
                extra.AppendLine($"ExitNodes {{{exitCountry}}}");
                extra.AppendLine("StrictNodes 1");
            }

            var torrcPath = Path.Combine(AppPaths.DataDir, "torrc");
            await File.WriteAllTextAsync(torrcPath, BuildTorrc(socksPort, controlPort, paths) + extra, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            StartProcess(paths, torrcPath);
            ct.ThrowIfCancellationRequested();
            _control = await ConnectControlAsync(controlPort, cookiePath, ct).ConfigureAwait(false);

            var version = await _control.SendAsync("GETINFO version").ConfigureAwait(false);
            TorVersion = version.GetInfo("version")?.Split(' ')[0];

            await _control.SendAsync("SETEVENTS CIRC STREAM HS_DESC BW").ConfigureAwait(false);
            await WaitForBootstrapAsync(ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            SetStatus(TorStatus.Running, "Connected");
            _ = Task.Run(async () =>
            {
                try { await PublishOnionSitesAsync().ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Write("Publishing onion sites failed: " + ex.Message); }
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    var running = _control;
                    if (running == null) return;
                    await LoadExitCountriesAsync(running, await GetConsensusAsync(running).ConfigureAwait(false)).ConfigureAwait(false);
                }
                catch (Exception ex) when (!_stopping)
                {
                    AppLog.Write("Loading exit countries failed: " + ex.Message);
                }
                catch
                {
                }
            });
            await ApplyHopsAsync().ConfigureAwait(false);
        }
        catch when (_stopping)
        {
            await CleanupAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? "Cancelled" : ex.Message;
            if (_lastError != null && ex is not InvalidOperationException) message = _lastError;
            AppLog.Write("Start failed: " + ex);
            await CleanupAsync().ConfigureAwait(false);
            SetStatus(TorStatus.Error, message);
        }
    }

    public async Task StopAsync()
    {
        var wasRunning = Status == TorStatus.Running;
        _stopping = true;
        _cts?.Cancel();
        if (_control != null)
        {
            try { await _control.SendAsync("SIGNAL HALT", TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        await CleanupAsync().ConfigureAwait(false);
        SetStatus(TorStatus.Stopped, wasRunning ? "Disconnected" : "Cancelled");
    }

    public void KillNow()
    {
        _stopping = true;
        _cts?.Cancel();
        try
        {
            if (_process is { HasExited: false }) _process.Kill(true);
        }
        catch
        {
        }
    }

    public async Task SetSocksPortAsync(int port)
    {
        if (Status != TorStatus.Running || _control == null)
        {
            SocksPort = port;
            return;
        }
        if (port == SocksPort) return;
        if (!PortHelper.IsFree(port))
            throw new InvalidOperationException($"Port {port} is already in use.");

        var reply = await _control.SendAsync($"SETCONF SocksPort=127.0.0.1:{port}").ConfigureAwait(false);
        if (!reply.IsOk) throw new InvalidOperationException("Tor rejected the new port: " + reply.Message);
        SocksPort = port;
    }

    public async Task SetHopsAsync(int hops)
    {
        hops = Math.Clamp(hops, MinHops, MaxHops);
        if (hops == _hops) return;
        _hops = hops;
        if (Status == TorStatus.Running) await ApplyHopsAsync().ConfigureAwait(false);
    }

    public async Task NewCircuitAsync()
    {
        if (Status != TorStatus.Running || _control == null) return;
        SetCircuitLoading(true);
        await _control.SendAsync("SIGNAL NEWNYM").ConfigureAwait(false);
        _displayedCircuitId = null;

        if (CustomMode)
        {
            await CloseCustomCircuitAsync().ConfigureAwait(false);
            await EnsureCustomCircuitAsync().ConfigureAwait(false);
        }
        else
        {
            await Task.Delay(1500).ConfigureAwait(false);
        }
        await RefreshCircuitAsync().ConfigureAwait(false);
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string BuildTorrc(int socksPort, int controlPort, TorPaths paths)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SocksPort 127.0.0.1:{socksPort}");
        sb.AppendLine($"ControlPort 127.0.0.1:{controlPort}");
        sb.AppendLine("CookieAuthentication 1");
        sb.AppendLine($"DataDirectory {Quote(AppPaths.DataDir)}");
        sb.AppendLine($"GeoIPFile {Quote(paths.GeoIp)}");
        sb.AppendLine($"GeoIPv6File {Quote(paths.GeoIp6)}");
        sb.AppendLine($"__OwningControllerProcess {Environment.ProcessId}");
        sb.AppendLine("Log notice stdout");
        return sb.ToString();
    }

    private void StartProcess(TorPaths paths, string torrcPath)
    {
        var psi = new ProcessStartInfo(paths.TorExe)
        {
            WorkingDirectory = Path.GetDirectoryName(paths.TorExe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        if (!OperatingSystem.IsWindows())
        {
            var libraries = psi.WorkingDirectory;
            var existing = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
            psi.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existing) ? libraries : libraries + ":" + existing;
        }
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(torrcPath);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => OnTorOutput(e.Data);
        process.ErrorDataReceived += (_, e) => OnTorOutput(e.Data);
        process.Exited += (_, _) => OnProcessExited();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
    }

    private void OnTorOutput(string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        var match = LogRegex().Match(line);
        if (match.Success && match.Groups[1].Value == "err") _lastError = match.Groups[2].Value.Trim();
        if (Status == TorStatus.Running && line.Contains("successfully opened a circuit", StringComparison.OrdinalIgnoreCase))
            _ = Task.Run(RefreshCircuitAsync);
    }

    private void OnProcessExited()
    {
        if (_stopping) return;
        _ = Task.Run(async () =>
        {
            if (Status == TorStatus.Running)
            {
                await CleanupAsync().ConfigureAwait(false);
                SetStatus(TorStatus.Error, _lastError ?? "Tor exited unexpectedly.");
            }
        });
    }

    private async Task<TorControlClient> ConnectControlAsync(int port, string cookiePath, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process is { HasExited: true })
                throw new InvalidOperationException(_lastError ?? "Tor failed to start.");

            if (File.Exists(cookiePath))
            {
                var client = new TorControlClient();
                try
                {
                    await client.ConnectAsync(port, ct).ConfigureAwait(false);
                    await client.AuthenticateWithCookieAsync(cookiePath).ConfigureAwait(false);
                    await client.SendAsync("TAKEOWNERSHIP").ConfigureAwait(false);
                    client.EventReceived += OnControlEvent;
                    return client;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("Timed out connecting to the Tor control port.");
    }

    private async Task WaitForBootstrapAsync(CancellationToken ct)
    {
        var last = -1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var reply = await _control!.SendAsync("GETINFO status/bootstrap-phase").ConfigureAwait(false);
            var match = ProgressRegex().Match(reply.GetInfo("status/bootstrap-phase") ?? string.Empty);
            if (match.Success)
            {
                var progress = int.Parse(match.Groups[1].Value);
                if (progress != last)
                {
                    last = progress;
                    BootstrapChanged?.Invoke(progress);
                    SetStatus(TorStatus.Starting, $"Bootstrapping... {progress}%");
                }
                if (progress >= 100) return;
            }
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    private async Task CleanupAsync()
    {
        var control = _control;
        _control = null;
        if (control != null) await control.DisposeAsync().ConfigureAwait(false);

        var process = _process;
        _process = null;
        if (process != null)
        {
            try
            {
                if (!process.HasExited && !process.WaitForExit(3000)) process.Kill(true);
            }
            catch
            {
            }
            process.Dispose();
        }

        _customCircuitId = null;
        _displayedCircuitId = null;
        _controllerAttaches = false;
        _circuitStatus.Clear();
        _circuitPurpose.Clear();
        _streamAttempts.Clear();
        foreach (var waiter in _circuitWaiters.Values) waiter.TrySetResult(false);
        _circuitWaiters.Clear();
        SetCircuitLoading(false);
        _onionCircuitId = null;
        _onionHost = null;
        _pendingOnionStreams.Clear();
        UpdateOnionLoading();
        ResetOnionSites();
        CircuitChanged?.Invoke(Array.Empty<CircuitHop>());
        OnionCircuitChanged?.Invoke(null, Array.Empty<CircuitHop>());
    }

    private void SetStatus(TorStatus status, string message)
    {
        Status = status;
        StatusChanged?.Invoke(status, message);
    }

    private async Task ApplyHopsAsync()
    {
        var control = _control;
        if (control == null) return;

        SetCircuitLoading(true);
        if (CustomMode)
        {
            await CloseCustomCircuitAsync().ConfigureAwait(false);
            var tuned = await control.SendAsync(
                "SETCONF __LeaveStreamsUnattached=1 LearnCircuitBuildTimeout=0 CircuitBuildTimeout=60 CircuitStreamTimeout=40").ConfigureAwait(false);
            if (!tuned.IsOk)
            {
                AppLog.Write("Long-circuit timeouts rejected: " + tuned.Message);
                tuned = await control.SendAsync("SETCONF __LeaveStreamsUnattached=1").ConfigureAwait(false);
            }
            _controllerAttaches = tuned.IsOk;
            if (!tuned.IsOk) AppLog.Write("Could not take over stream attachment: " + tuned.Message);
            try
            {
                await EnsureCustomCircuitAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        else
        {
            await control.SendAsync(
                "RESETCONF __LeaveStreamsUnattached LearnCircuitBuildTimeout CircuitBuildTimeout CircuitStreamTimeout").ConfigureAwait(false);
            _controllerAttaches = false;
            await CloseCustomCircuitAsync().ConfigureAwait(false);
        }
        _displayedCircuitId = null;
        await RefreshCircuitAsync().ConfigureAwait(false);
    }

    private async Task CloseCustomCircuitAsync(string? reason = null)
    {
        var id = _customCircuitId;
        _customCircuitId = null;
        if (id != null && _control != null)
        {
            if (reason != null) AppLog.Write($"Closing circuit {id}: {reason}");
            try { await _control.SendAsync($"CLOSECIRCUIT {id}").ConfigureAwait(false); } catch { }
        }
    }

    private void OnControlEvent(TorReply reply)
    {
        var parts = reply.FirstLine.Split(' ');
        if (parts.Length < 3) return;

        switch (parts[0])
        {
            case "CIRC":
                OnCircuitEvent(parts);
                break;
            case "STREAM" when parts.Length >= 4:
                TrackOnionStream(parts);
                _ = Task.Run(() => OnStreamEventAsync(parts));
                break;
            case "HS_DESC":
                OnHsDescEvent(parts);
                break;
            case "BW":
                if (long.TryParse(parts[1], out var read) && long.TryParse(parts[2], out var written))
                    BandwidthChanged?.Invoke(read, written);
                break;
        }
    }

    private void OnCircuitEvent(string[] parts)
    {
        var id = parts[1];
        var status = parts[2];
        _circuitStatus[id] = status;
        var purposeToken = parts.FirstOrDefault(p => p.StartsWith("PURPOSE=", StringComparison.Ordinal));
        if (purposeToken != null) _circuitPurpose[id] = purposeToken["PURPOSE=".Length..];

        if (status is "BUILT" or "FAILED" or "CLOSED" && _circuitWaiters.TryRemove(id, out var waiter))
            waiter.TrySetResult(status == "BUILT");

        if (status is "FAILED" or "CLOSED")
        {
            _circuitStatus.TryRemove(id, out _);
            _circuitPurpose.TryRemove(id, out _);
            if (id == _customCircuitId || id == _displayedCircuitId)
                AppLog.Write($"Circuit {id} {status}: " + string.Join(' ', parts.Where(p => p.Contains("REASON="))));
            if (id == _onionCircuitId)
            {
                _onionCircuitId = null;
                _onionHost = null;
                _ = Task.Run(RefreshOnionCircuitAsync);
            }
            if (id == _customCircuitId)
            {
                _customCircuitId = null;
                if (CustomMode && Status == TorStatus.Running)
                {
                    SetCircuitLoading(true);
                    _ = Task.Run(async () =>
                    {
                        try { await EnsureCustomCircuitAsync().ConfigureAwait(false); } catch { }
                        await RefreshCircuitAsync().ConfigureAwait(false);
                    });
                }
            }
            else if (id == _displayedCircuitId)
            {
                _displayedCircuitId = null;
                if (Status == TorStatus.Running) SetCircuitLoading(true);
                _ = Task.Run(RefreshCircuitAsync);
            }
        }
        else if (status == "BUILT" && !CustomMode && _displayedCircuitId == null)
        {
            _ = Task.Run(RefreshCircuitAsync);
        }
        else if (status == "LAUNCHED" && !CustomMode && _displayedCircuitId == null && Status == TorStatus.Running)
        {
            SetCircuitLoading(true);
        }
    }

    private async Task OnStreamEventAsync(string[] parts)
    {
        var control = _control;
        if (control == null) return;

        var streamId = parts[1];
        var status = parts[2];
        var circuitId = parts[3];

        var streamHost = parts.Length > 4 ? parts[4].Split(':')[0] : string.Empty;
        var isOnion = streamHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase);

        if (status is "CLOSED" or "FAILED")
        {
            _streamAttempts.TryRemove(streamId, out _);
            return;
        }

        if (status == "SUCCEEDED" && circuitId != "0" && isOnion)
        {
            if (circuitId != _onionCircuitId || streamHost != _onionHost)
            {
                _onionCircuitId = circuitId;
                _onionHost = streamHost;
                await RefreshOnionCircuitAsync().ConfigureAwait(false);
            }
            return;
        }

        if (!_controllerAttaches)
        {
            if (CustomMode || status != "SUCCEEDED" || circuitId == "0") return;
            if (parts.Length > 4 && parts[4].Split(':')[0].EndsWith(".onion", StringComparison.OrdinalIgnoreCase)) return;
            if (_circuitPurpose.TryGetValue(circuitId, out var purpose) && !IsExitPurpose(purpose)) return;
            if (circuitId == _displayedCircuitId)
            {
                _displayedHasTraffic = true;
            }
            else if (_displayedCircuitId == null || !_displayedHasTraffic)
            {
                _displayedCircuitId = circuitId;
                _displayedHasTraffic = true;
                await RefreshCircuitAsync().ConfigureAwait(false);
            }
            return;
        }

        if (status is not ("NEW" or "NEWRESOLVE" or "DETACHED") || circuitId != "0") return;
        if (parts.Any(p => p.StartsWith("PURPOSE=", StringComparison.Ordinal) && p != "PURPOSE=USER")) return;

        var target = parts.Length > 4 ? parts[4] : string.Empty;
        var separator = target.LastIndexOf(':');
        var host = separator > 0 ? target[..separator] : target;
        if (host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var handOff = await control.SendAsync($"ATTACHSTREAM {streamId} 0").ConfigureAwait(false);
                if (!handOff.IsOk) AppLog.Write($"Hand off onion stream {streamId} failed: {handOff.Message}");
            }
            catch
            {
            }
            return;
        }

        var refusedByExit = parts.Any(p => p.Contains("REASON=EXITPOLICY", StringComparison.Ordinal));
        var attempts = _streamAttempts.AddOrUpdate(streamId, 1, (_, n) => n + 1);
        try
        {
            if (attempts > 3 || refusedByExit)
            {
                await control.SendAsync($"CLOSESTREAM {streamId} 1").ConfigureAwait(false);
                return;
            }

            for (var i = 0; i < 2; i++)
            {
                var circuit = await EnsureCustomCircuitAsync().ConfigureAwait(false);
                var reply = await control.SendAsync($"ATTACHSTREAM {streamId} {circuit}").ConfigureAwait(false);
                if (reply.IsOk) return;
                if (reply.Message.Contains("not managed by controller", StringComparison.OrdinalIgnoreCase)) return;
                if (reply.Message.Contains("stream", StringComparison.OrdinalIgnoreCase)
                    && !reply.Message.Contains("circuit", StringComparison.OrdinalIgnoreCase)) return;

                var circuitGone = !_circuitStatus.TryGetValue(circuit, out var circuitState) || circuitState != "BUILT";
                AppLog.Write($"Attach stream {streamId} to circuit {circuit} failed: {reply.Message}");
                if (!circuitGone) break;
                if (_customCircuitId == circuit) await CloseCustomCircuitAsync("unusable").ConfigureAwait(false);
            }
            await control.SendAsync($"CLOSESTREAM {streamId} 1").ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<string> EnsureCustomCircuitAsync()
    {
        var existing = _customCircuitId;
        if (existing != null) return existing;

        await _buildLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_customCircuitId != null) return _customCircuitId;
            var control = _control ?? throw new InvalidOperationException("Tor is not running.");
            SetCircuitLoading(true);
            var relays = await GetConsensusAsync(control).ConfigureAwait(false);

            Func<RelayInfo, bool>? exitFilter = null;
            if (_exitCountry is { } exitCountry)
            {
                await LoadExitCountriesAsync(control, relays).ConfigureAwait(false);
                exitFilter = r => _addressCountry.TryGetValue(r.Address, out var country) && country == exitCountry;
            }

            for (var attempt = 0; attempt < 6; attempt++)
            {
                var path = PickPath(relays, _hops, exitFilter);
                if (path == null) break;

                var reply = await control.SendAsync(
                    $"EXTENDCIRCUIT 0 {string.Join(',', path.Select(r => r.Fingerprint))} purpose=general").ConfigureAwait(false);
                if (!reply.IsOk) continue;

                var id = reply.FirstLine.Split(' ').ElementAtOrDefault(1);
                if (id == null) continue;

                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _circuitWaiters[id] = waiter;
                if (_circuitStatus.TryGetValue(id, out var known) && known is "BUILT" or "FAILED" or "CLOSED")
                {
                    _circuitWaiters.TryRemove(id, out _);
                    waiter.TrySetResult(known == "BUILT");
                }

                bool built;
                try
                {
                    built = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(65)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    built = false;
                }
                _circuitWaiters.TryRemove(id, out _);

                if (built && CustomMode)
                {
                    _customCircuitId = id;
                    _ = Task.Run(RefreshCircuitAsync);
                    return id;
                }
                try { await control.SendAsync($"CLOSECIRCUIT {id}").ConfigureAwait(false); } catch { }
                if (!CustomMode) break;
            }
            SetCircuitLoading(false);
            throw new InvalidOperationException("Could not build a custom circuit.");
        }
        finally
        {
            _buildLock.Release();
        }
    }

    private async Task<List<RelayInfo>> GetConsensusAsync(TorControlClient control)
    {
        if (_consensus != null && DateTime.UtcNow - _consensusLoadedAt < TimeSpan.FromMinutes(30))
            return _consensus;

        var reply = await control.SendAsync("GETINFO ns/all", TimeSpan.FromSeconds(120)).ConfigureAwait(false);
        var data = reply.GetInfo("ns/all") ?? string.Empty;
        var relays = new List<RelayInfo>();

        string? nickname = null, fingerprint = null, address = null;
        HashSet<string>? flags = null;
        long bandwidth = 0;

        void Flush()
        {
            if (nickname != null && fingerprint != null && address != null && flags != null)
                relays.Add(new RelayInfo(fingerprint, nickname, address, flags, Math.Max(bandwidth, 1)));
            nickname = fingerprint = address = null;
            flags = null;
            bandwidth = 0;
        }

        foreach (var raw in data.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("r ", StringComparison.Ordinal))
            {
                Flush();
                var tokens = line.Split(' ');
                if (tokens.Length < 6) continue;
                nickname = tokens[1];
                fingerprint = IdentityToHex(tokens[2]);
                address = tokens[^3];
            }
            else if (line.StartsWith("s ", StringComparison.Ordinal))
            {
                flags = new HashSet<string>(line[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
            else if (line.StartsWith("w ", StringComparison.Ordinal))
            {
                var bw = line.Split(' ').FirstOrDefault(t => t.StartsWith("Bandwidth=", StringComparison.Ordinal));
                if (bw != null) long.TryParse(bw["Bandwidth=".Length..], out bandwidth);
            }
        }
        Flush();

        foreach (var relay in relays)
        {
            _relayLookup.TryAdd(relay.Fingerprint, (relay.Address, string.Empty));
        }

        _consensus = relays;
        _consensusLoadedAt = DateTime.UtcNow;
        return relays;
    }

    private static string? IdentityToHex(string base64)
    {
        try
        {
            var padded = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            return Convert.ToHexString(Convert.FromBase64String(padded));
        }
        catch
        {
            return null;
        }
    }

    private static List<RelayInfo>? PickPath(List<RelayInfo> relays, int hops, Func<RelayInfo, bool>? exitFilter)
    {
        static bool Usable(RelayInfo r) =>
            r.Flags.Contains("Running") && r.Flags.Contains("Valid") && r.Flags.Contains("Fast") && r.Flags.Contains("Stable");

        var usedSubnets = new HashSet<string>();
        var usedIds = new HashSet<string>();

        RelayInfo? Pick(Func<RelayInfo, bool> filter)
        {
            var candidates = relays.Where(r => Usable(r) && filter(r)
                && !usedIds.Contains(r.Fingerprint) && !usedSubnets.Contains(r.Subnet16)).ToList();
            if (candidates.Count == 0) return null;

            var total = candidates.Sum(r => r.Bandwidth);
            var target = Random.Shared.NextInt64(total);
            foreach (var candidate in candidates)
            {
                target -= candidate.Bandwidth;
                if (target < 0)
                {
                    usedIds.Add(candidate.Fingerprint);
                    usedSubnets.Add(candidate.Subnet16);
                    return candidate;
                }
            }
            return candidates[^1];
        }

        var exit = Pick(r => r.Flags.Contains("Exit") && !r.Flags.Contains("BadExit") && (exitFilter == null || exitFilter(r)));
        var guard = Pick(r => r.Flags.Contains("Guard"));
        if (exit == null || guard == null) return null;

        var path = new List<RelayInfo> { guard };
        for (var i = 0; i < hops - 2; i++)
        {
            var middle = Pick(r => !r.Flags.Contains("Exit"));
            if (middle == null) return null;
            path.Add(middle);
        }
        path.Add(exit);
        return path;
    }

    private async Task RefreshCircuitAsync()
    {
        var control = _control;
        if (control == null || Status != TorStatus.Running) return;

        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var reply = await control.SendAsync("GETINFO circuit-status").ConfigureAwait(false);
            var all = (reply.GetInfo("circuit-status") ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim().Split(' '))
                .Where(p => p.Length >= 2)
                .ToList();
            var circuits = all.Where(p => p.Length >= 3 && p[1] == "BUILT" && p[2].StartsWith('$')).ToList();
            var building = all.Any(p => p[1] is "LAUNCHED" or "EXTENDED" && p.Contains("PURPOSE=GENERAL"));

            string[]? selected;
            if (CustomMode)
            {
                selected = circuits.FirstOrDefault(p => p[0] == _customCircuitId);
            }
            else
            {
                static bool ExitCircuit(string[] p) =>
                    p.Any(t => t.StartsWith("PURPOSE=", StringComparison.Ordinal) && IsExitPurpose(t["PURPOSE=".Length..]))
                    && !p.Any(t => t.StartsWith("BUILD_FLAGS=", StringComparison.Ordinal)
                        && (t.Contains("IS_INTERNAL") || t.Contains("ONEHOP_TUNNEL")));

                selected = circuits.FirstOrDefault(p => p[0] == _displayedCircuitId && ExitCircuit(p));
                if (selected == null)
                {
                    selected = circuits
                        .Where(ExitCircuit)
                        .OrderByDescending(p => int.TryParse(p[0], out var n) ? n : 0)
                        .FirstOrDefault();
                    _displayedCircuitId = selected?[0];
                    _displayedHasTraffic = false;
                }
            }

            if (selected == null)
            {
                SetCircuitLoading(building || (CustomMode && _buildLock.CurrentCount == 0));
                CircuitChanged?.Invoke(Array.Empty<CircuitHop>());
                return;
            }

            var entryRole = _useBridges ? "Bridge" : CustomMode ? "Entry" : "Guard";
            var result = await BuildHopsAsync(control, selected[2], (i, count) =>
                i == 0 ? entryRole : i == count - 1 ? "Exit" : "Middle").ConfigureAwait(false);
            SetCircuitLoading(false);
            CircuitChanged?.Invoke(result);
        }
        catch
        {
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<List<CircuitHop>> BuildHopsAsync(TorControlClient control, string path, Func<int, int, string> role)
    {
        var hops = path.Split(',');
        var result = new List<CircuitHop>();
        for (var i = 0; i < hops.Length; i++)
        {
            var hop = hops[i].TrimStart('$');
            var separator = hop.IndexOfAny(new[] { '~', '=' });
            var fingerprint = separator >= 0 ? hop[..separator] : hop;
            var nickname = separator >= 0 ? hop[(separator + 1)..] : fingerprint[..Math.Min(8, fingerprint.Length)];
            var (address, country) = await LookupRelayAsync(control, fingerprint).ConfigureAwait(false);
            result.Add(new CircuitHop(fingerprint, nickname, address, country, role(i, hops.Length)));
        }
        return result;
    }

    private async Task RefreshOnionCircuitAsync()
    {
        var control = _control;
        var id = _onionCircuitId;
        if (control == null || Status != TorStatus.Running) return;
        if (id == null)
        {
            OnionCircuitChanged?.Invoke(null, Array.Empty<CircuitHop>());
            return;
        }

        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var reply = await control.SendAsync("GETINFO circuit-status").ConfigureAwait(false);
            var line = (reply.GetInfo("circuit-status") ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim().Split(' '))
                .FirstOrDefault(p => p.Length >= 3 && p[0] == id && p[2].StartsWith('$'));
            if (line == null)
            {
                OnionCircuitChanged?.Invoke(null, Array.Empty<CircuitHop>());
                return;
            }

            var hops = await BuildHopsAsync(control, line[2], (i, count) =>
                i == 0 ? "Guard" : i == count - 1 ? "Rendezvous" : "Middle").ConfigureAwait(false);
            OnionCircuitChanged?.Invoke(_onionHost, hops);
        }
        catch
        {
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<(string Address, string Country)> LookupRelayAsync(TorControlClient control, string fingerprint)
    {
        if (_relayLookup.TryGetValue(fingerprint, out var cached) && cached.Country.Length > 0)
            return cached;

        var address = cached.Address;
        if (string.IsNullOrEmpty(address))
        {
            var ns = await control.SendAsync($"GETINFO ns/id/{fingerprint}").ConfigureAwait(false);
            var rLine = (ns.GetInfo($"ns/id/{fingerprint}") ?? string.Empty)
                .Split('\n').FirstOrDefault(l => l.StartsWith("r ", StringComparison.Ordinal));
            var tokens = rLine?.Split(' ');
            address = tokens is { Length: >= 6 } ? tokens[^3] : string.Empty;
        }

        var country = string.Empty;
        if (!string.IsNullOrEmpty(address))
        {
            var geo = await control.SendAsync($"GETINFO ip-to-country/{address}").ConfigureAwait(false);
            country = geo.GetInfo($"ip-to-country/{address}") ?? string.Empty;
            if (country == "??") country = string.Empty;
        }

        var result = (address ?? string.Empty, country);
        _relayLookup[fingerprint] = result;
        return result;
    }
}
