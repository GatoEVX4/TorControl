using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TorControl.Services;

public enum OnionSiteState
{
    Offline,
    Publishing,
    Online,
    Error
}

public sealed class OnionSite
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int OnionPort { get; set; } = 80;
    public int LocalPort { get; set; } = 8080;
    public bool Enabled { get; set; } = true;
    public string? Address { get; set; }
    public string? ProtectedKey { get; set; }

    [JsonIgnore]
    public OnionSiteState State { get; set; }

    [JsonIgnore]
    public string? Error { get; set; }
}

public sealed record OnionSiteInfo(
    string Id,
    string Name,
    int OnionPort,
    int LocalPort,
    bool Enabled,
    string? Address,
    bool HasKey,
    OnionSiteState State,
    string? Error);

public static class OnionSiteStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static List<OnionSite> Load()
    {
        try
        {
            if (File.Exists(AppPaths.OnionSitesFile))
            {
                var sites = JsonSerializer.Deserialize<List<OnionSite>>(File.ReadAllText(AppPaths.OnionSitesFile));
                if (sites != null)
                    return sites.Where(s => s is { OnionPort: >= 1 and <= 65535, LocalPort: >= 1 and <= 65535 }).ToList();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Could not read onion sites: " + ex.Message);
        }
        return new List<OnionSite>();
    }

    public static void Save(IEnumerable<OnionSite> sites)
    {
        AppPaths.Ensure();
        var temp = AppPaths.OnionSitesFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(sites, Options));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, AppPaths.OnionSitesFile, true);
    }

    private const string PlainPrefix = "plain:";

    private const string KeyPrefix = "ED25519-V3:";
    private const string TorKeyFileHeader = "== ed25519v1-secret: type0 ==";

    public static string ParseKeyFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new InvalidOperationException("The key file does not exist.");
        if (info.Length is 0 or > 4096) throw new InvalidOperationException("That file is not an onion service key.");

        var bytes = File.ReadAllBytes(path);
        byte[]? secret = null;

        if (bytes.Length == 96 && Encoding.ASCII.GetString(bytes, 0, TorKeyFileHeader.Length) == TorKeyFileHeader)
        {
            secret = bytes[32..];
        }
        else
        {
            var text = Encoding.UTF8.GetString(bytes).Trim().Trim('\uFEFF');
            if (text.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase)) text = text[KeyPrefix.Length..];
            try
            {
                secret = Convert.FromBase64String(text.Trim());
            }
            catch (FormatException)
            {
            }
        }

        if (secret is not { Length: 64 })
            throw new InvalidOperationException(
                "That file is not an onion service key. Pick an hs_ed25519_secret_key file or a text file with an ED25519-V3 key.");
        return KeyPrefix + Convert.ToBase64String(secret);
    }

    public static byte[] ToTorKeyFile(string key)
    {
        var secret = Convert.FromBase64String(key[KeyPrefix.Length..]);
        var file = new byte[96];
        Encoding.ASCII.GetBytes(TorKeyFileHeader).CopyTo(file, 0);
        secret.CopyTo(file, 32);
        return file;
    }

    public static string ProtectKey(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        return OperatingSystem.IsWindows()
            ? Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser))
            : PlainPrefix + Convert.ToBase64String(bytes);
    }

    public static string? UnprotectKey(string protectedKey)
    {
        try
        {
            if (protectedKey.StartsWith(PlainPrefix, StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(protectedKey[PlainPrefix.Length..]));
            if (!OperatingSystem.IsWindows()) return null;
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(protectedKey), null, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return null;
        }
    }
}
