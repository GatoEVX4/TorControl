using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TorControl.Services;

public sealed record TorPaths(string TorExe, string GeoIp, string GeoIp6);

public sealed partial class TorInstaller
{
    private static readonly string[] Mirrors =
    {
        "https://dist.torproject.org/torbrowser/",
        "https://archive.torproject.org/tor-package-archive/torbrowser/"
    };

    [GeneratedRegex("href=\"(\\d+(?:\\.\\d+)+)/\"")]
    private static partial Regex VersionRegex();

    private static string ExeName => OperatingSystem.IsWindows() ? "tor.exe" : "tor";

    private static string BundlePlatform
    {
        get
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
            if (OperatingSystem.IsWindows())
                return arch == System.Runtime.InteropServices.Architecture.X86 ? "windows-i686" : "windows-x86_64";
            if (OperatingSystem.IsLinux())
            {
                return arch switch
                {
                    System.Runtime.InteropServices.Architecture.X64 => "linux-x86_64",
                    System.Runtime.InteropServices.Architecture.Arm64 => "linux-aarch64",
                    System.Runtime.InteropServices.Architecture.X86 => "linux-i686",
                    _ => throw new PlatformNotSupportedException("There is no Tor Expert Bundle for this processor.")
                };
            }
            if (OperatingSystem.IsMacOS())
                return arch == System.Runtime.InteropServices.Architecture.Arm64 ? "macos-aarch64" : "macos-x86_64";
            throw new PlatformNotSupportedException("There is no Tor Expert Bundle for this system.");
        }
    }

    public static TorPaths? FindInstalled()
    {
        if (!Directory.Exists(AppPaths.TorDir)) return null;
        var exe = Directory.EnumerateFiles(AppPaths.TorDir, ExeName, SearchOption.AllDirectories)
            .FirstOrDefault(path => !Path.GetRelativePath(AppPaths.TorDir, path)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Contains("debug", StringComparer.OrdinalIgnoreCase));
        var geoIp = Directory.EnumerateFiles(AppPaths.TorDir, "geoip", SearchOption.AllDirectories).FirstOrDefault();
        var geoIp6 = Directory.EnumerateFiles(AppPaths.TorDir, "geoip6", SearchOption.AllDirectories).FirstOrDefault();
        return exe != null && geoIp != null && geoIp6 != null ? new TorPaths(exe, geoIp, geoIp6) : null;
    }

    public async Task<TorPaths> EnsureInstalledAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var installed = FindInstalled();
        if (installed != null) return installed;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TorControl/1.0");

        var platform = BundlePlatform;
        Exception? lastError = null;

        foreach (var mirror in Mirrors)
        {
            try
            {
                progress?.Report("Looking up latest Tor release...");
                var versions = await GetVersionsAsync(http, mirror, ct).ConfigureAwait(false);
                foreach (var version in versions.Take(4))
                {
                    var fileName = $"tor-expert-bundle-{platform}-{version}.tar.gz";
                    var url = $"{mirror}{version}/{fileName}";
                    using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), ct).ConfigureAwait(false);
                    if (!head.IsSuccessStatusCode) continue;

                    var archive = await DownloadAsync(http, url, version, progress, ct).ConfigureAwait(false);
                    try
                    {
                        await VerifyAsync(http, $"{mirror}{version}/sha256sums-signed-build.txt", fileName, archive, ct).ConfigureAwait(false);
                        progress?.Report("Extracting Tor...");
                        await ExtractAsync(archive, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        TryDelete(archive);
                    }

                    return FindInstalled() ?? throw new InvalidOperationException("Tor bundle extracted but tor.exe was not found.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Write($"Install from {mirror} failed: {ex}");
                lastError = ex;
            }
        }

        throw new InvalidOperationException($"Could not download the Tor Expert Bundle. {lastError?.Message}", lastError);
    }

    private static async Task<List<Version>> GetVersionsAsync(HttpClient http, string mirror, CancellationToken ct)
    {
        var html = await http.GetStringAsync(mirror, ct).ConfigureAwait(false);
        return VersionRegex().Matches(html)
            .Select(m => Version.TryParse(m.Groups[1].Value, out var v) ? v : null)
            .Where(v => v != null)
            .Distinct()
            .OrderByDescending(v => v)
            .ToList()!;
    }

    private static async Task<string> DownloadAsync(HttpClient http, string url, Version version, IProgress<string>? progress, CancellationToken ct)
    {
        var target = Path.Combine(Path.GetTempPath(), $"tor-expert-bundle-{Guid.NewGuid():N}.tar.gz");
        try
        {
            await DownloadToFileAsync(http, url, target, version, progress, ct).ConfigureAwait(false);
            return target;
        }
        catch
        {
            TryDelete(target);
            throw;
        }
    }

    private static async Task DownloadToFileAsync(HttpClient http, string url, string target, Version version, IProgress<string>? progress, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = File.Create(target);
        var buffer = new byte[81920];
        long read = 0;
        int lastPercent = -1;
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total is > 0)
            {
                var percent = (int)(read * 100 / total.Value);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report($"Downloading Tor {version}... {percent}%");
                }
            }
        }
    }

    private static async Task VerifyAsync(HttpClient http, string sumsUrl, string fileName, string archive, CancellationToken ct)
    {
        string sums;
        try
        {
            sums = await http.GetStringAsync(sumsUrl, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return;
        }

        var expected = sums.Split('\n')
            .Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1] == fileName)?[0];
        if (expected == null) return;

        await using var stream = File.OpenRead(archive);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Downloaded Tor bundle failed SHA-256 verification.");
    }

    private static async Task ExtractAsync(string archive, CancellationToken ct)
    {
        var staging = AppPaths.TorDir + ".tmp";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);

        await using (var file = File.OpenRead(archive))
        await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        {
            await TarFile.ExtractToDirectoryAsync(gzip, staging, true, ct).ConfigureAwait(false);
        }

        if (Directory.Exists(AppPaths.TorDir)) Directory.Delete(AppPaths.TorDir, true);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(staging, AppPaths.TorDir);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (attempt < 10)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (Exception) when (attempt >= 10)
            {
                CopyDirectory(staging, AppPaths.TorDir);
                try { Directory.Delete(staging, true); } catch { }
                return;
            }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
