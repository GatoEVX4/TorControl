namespace TorControl.Services;

public sealed partial class TorService
{
    private readonly object _sitesLock = new();
    private readonly SemaphoreSlim _sitesGate = new(1, 1);
    private List<OnionSite>? _sites;

    public event Action? OnionSitesChanged;

    private List<OnionSite> Sites
    {
        get
        {
            lock (_sitesLock) return _sites ??= OnionSiteStore.Load();
        }
    }

    public IReadOnlyList<OnionSiteInfo> GetOnionSites()
    {
        lock (_sitesLock)
        {
            return Sites
                .Select(s => new OnionSiteInfo(
                    s.Id, s.Name, s.OnionPort, s.LocalPort, s.Enabled, s.Address, s.ProtectedKey != null, s.State, s.Error))
                .ToList();
        }
    }

    public async Task AddOnionSiteAsync(string name, int onionPort, int localPort, string? existingKey = null)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("Give the site a name.");
        if (onionPort is < 1 or > 65535) throw new InvalidOperationException("The onion port must be between 1 and 65535.");
        if (localPort is < 1 or > 65535) throw new InvalidOperationException("The local port must be between 1 and 65535.");

        await _sitesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var site = new OnionSite { Name = name, OnionPort = onionPort, LocalPort = localPort };
            if (existingKey != null)
            {
                OnionSite? duplicate;
                lock (_sitesLock)
                {
                    duplicate = Sites.FirstOrDefault(s =>
                        s.ProtectedKey != null && OnionSiteStore.UnprotectKey(s.ProtectedKey) == existingKey);
                }
                if (duplicate != null)
                    throw new InvalidOperationException($"That key is already used by \"{duplicate.Name}\".");
                site.ProtectedKey = OnionSiteStore.ProtectKey(existingKey);
            }
            lock (_sitesLock) Sites.Add(site);
            try
            {
                SaveSites();
            }
            catch
            {
                lock (_sitesLock) Sites.Remove(site);
                throw;
            }
            await PublishSiteAsync(site).ConfigureAwait(false);

            if (existingKey != null && site.State == OnionSiteState.Error)
            {
                var error = site.Error ?? "Tor rejected the key.";
                lock (_sitesLock) Sites.Remove(site);
                try { SaveSites(); } catch { }
                throw new InvalidOperationException(error);
            }
        }
        finally
        {
            _sitesGate.Release();
            OnionSitesChanged?.Invoke();
        }
    }

    public async Task RenameOnionSiteAsync(string id, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("Give the site a name.");
        if (name.Length > 40) name = name[..40];

        await _sitesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var site = FindSite(id);
            if (site == null || site.Name == name) return;
            var previous = site.Name;
            site.Name = name;
            try
            {
                SaveSites();
            }
            catch
            {
                site.Name = previous;
                throw;
            }
        }
        finally
        {
            _sitesGate.Release();
            OnionSitesChanged?.Invoke();
        }
    }

    public byte[] ExportOnionSiteKey(string id)
    {
        var site = FindSite(id) ?? throw new InvalidOperationException("That site no longer exists.");
        if (site.ProtectedKey == null)
            throw new InvalidOperationException("This site has no key yet. Connect Tor once to create it.");
        var key = OnionSiteStore.UnprotectKey(site.ProtectedKey)
            ?? throw new InvalidOperationException("The private key can't be decrypted with this Windows account.");
        return OnionSiteStore.ToTorKeyFile(key);
    }

    public async Task SetOnionSiteEnabledAsync(string id, bool enabled)
    {
        await _sitesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var site = FindSite(id);
            if (site == null || site.Enabled == enabled) return;
            site.Enabled = enabled;
            SaveSites();
            if (enabled)
                await PublishSiteAsync(site).ConfigureAwait(false);
            else
                await UnpublishSiteAsync(site).ConfigureAwait(false);
        }
        finally
        {
            _sitesGate.Release();
            OnionSitesChanged?.Invoke();
        }
    }

    public async Task RemoveOnionSiteAsync(string id)
    {
        await _sitesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var site = FindSite(id);
            if (site == null) return;
            await UnpublishSiteAsync(site).ConfigureAwait(false);
            lock (_sitesLock) Sites.Remove(site);
            SaveSites();
        }
        finally
        {
            _sitesGate.Release();
            OnionSitesChanged?.Invoke();
        }
    }

    private async Task PublishOnionSitesAsync()
    {
        await _sitesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<OnionSite> enabled;
            lock (_sitesLock) enabled = Sites.Where(s => s.Enabled).ToList();
            foreach (var site in enabled)
                await PublishSiteAsync(site).ConfigureAwait(false);
        }
        finally
        {
            _sitesGate.Release();
            OnionSitesChanged?.Invoke();
        }
    }

    private async Task PublishSiteAsync(OnionSite site)
    {
        var control = _control;
        if (control == null || Status != TorStatus.Running || !site.Enabled) return;

        string keyArgument;
        if (site.ProtectedKey == null)
        {
            keyArgument = "NEW:ED25519-V3";
        }
        else if (OnionSiteStore.UnprotectKey(site.ProtectedKey) is { } key)
        {
            keyArgument = key;
        }
        else
        {
            SetSiteState(site, OnionSiteState.Error, "The private key can't be decrypted with this Windows account.");
            return;
        }

        SetSiteState(site, OnionSiteState.Publishing, null);
        try
        {
            var reply = await control.SendAsync(
                $"ADD_ONION {keyArgument} Port={site.OnionPort},127.0.0.1:{site.LocalPort}").ConfigureAwait(false);

            if (!reply.IsOk)
            {
                if (reply.Message.Contains("collision", StringComparison.OrdinalIgnoreCase))
                {
                    AppLog.Write($"ADD_ONION collision for site {site.Id}: {reply.Message}");
                    if (site.Address == null && await FindUnclaimedServiceIdAsync(control).ConfigureAwait(false) is { } found)
                    {
                        site.Address = found;
                        try { SaveSites(); } catch { }
                    }
                    SetSiteState(site, OnionSiteState.Online, null);
                    return;
                }
                AppLog.Write($"ADD_ONION failed for site {site.Id}: {reply.Code}");
                SetSiteState(site, OnionSiteState.Error, "Tor rejected the site: " + reply.Message);
                return;
            }

            var serviceId = reply.GetInfo("ServiceID");
            if (site.ProtectedKey == null)
            {
                var privateKey = reply.GetInfo("PrivateKey");
                if (serviceId == null || privateKey == null)
                {
                    if (serviceId != null) await DeleteOnionAsync(control, serviceId).ConfigureAwait(false);
                    SetSiteState(site, OnionSiteState.Error, "Tor did not return the new site's key.");
                    return;
                }

                site.Address = serviceId;
                site.ProtectedKey = OnionSiteStore.ProtectKey(privateKey);
                try
                {
                    SaveSites();
                }
                catch (Exception ex)
                {
                    await DeleteOnionAsync(control, serviceId).ConfigureAwait(false);
                    site.Address = null;
                    site.ProtectedKey = null;
                    SetSiteState(site, OnionSiteState.Error, "Could not save the site's key: " + ex.Message);
                    return;
                }
            }
            else if (site.Address == null && serviceId != null)
            {
                site.Address = serviceId;
                try { SaveSites(); } catch { }
            }

            if (_control != control) SetSiteState(site, OnionSiteState.Offline, null);
        }
        catch (Exception ex)
        {
            if (_control != control || Status != TorStatus.Running)
                SetSiteState(site, OnionSiteState.Offline, null);
            else
                SetSiteState(site, OnionSiteState.Error, ex.Message);
        }
    }

    private async Task UnpublishSiteAsync(OnionSite site)
    {
        var control = _control;
        if (control != null && site.Address != null && site.State is OnionSiteState.Publishing or OnionSiteState.Online)
            await DeleteOnionAsync(control, site.Address).ConfigureAwait(false);
        SetSiteState(site, OnionSiteState.Offline, null);
    }

    private async Task<string?> FindUnclaimedServiceIdAsync(TorControlClient control)
    {
        var reply = await control.SendAsync("GETINFO onions/current").ConfigureAwait(false);
        var ids = (reply.GetInfo("onions/current") ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        HashSet<string> known;
        lock (_sitesLock)
            known = Sites.Where(s => s.Address != null).Select(s => s.Address!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unclaimed = ids.Where(id => !known.Contains(id)).ToList();
        return unclaimed.Count == 1 ? unclaimed[0] : null;
    }

    private static async Task DeleteOnionAsync(TorControlClient control, string serviceId)
    {
        try { await control.SendAsync($"DEL_ONION {serviceId}").ConfigureAwait(false); } catch { }
    }

    private void OnHsDescEvent(string[] parts)
    {
        if (parts[1] != "UPLOADED") return;
        OnionSite? site;
        lock (_sitesLock)
            site = Sites.FirstOrDefault(s => string.Equals(s.Address, parts[2], StringComparison.OrdinalIgnoreCase));
        if (site is not { State: OnionSiteState.Publishing }) return;
        SetSiteState(site, OnionSiteState.Online, null);
    }

    private void ResetOnionSites()
    {
        lock (_sitesLock)
        {
            if (_sites == null) return;
            foreach (var site in _sites)
            {
                site.State = OnionSiteState.Offline;
                site.Error = null;
            }
        }
        OnionSitesChanged?.Invoke();
    }

    private OnionSite? FindSite(string id)
    {
        lock (_sitesLock) return Sites.FirstOrDefault(s => s.Id == id);
    }

    private void SaveSites()
    {
        lock (_sitesLock) OnionSiteStore.Save(Sites);
    }

    private void SetSiteState(OnionSite site, OnionSiteState state, string? error)
    {
        site.State = state;
        site.Error = error;
        OnionSitesChanged?.Invoke();
    }
}
