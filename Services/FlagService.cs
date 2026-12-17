using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;

namespace TorControl.Services;

public sealed class FlagService
{
    private readonly ConcurrentDictionary<string, Task<string?>> _requests = new();
    private HttpClient? _client;
    private int _clientPort;

    public Task<string?> GetFlagAsync(string countryCode, int socksPort)
    {
        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2) return Task.FromResult<string?>(null);
        countryCode = countryCode.ToLowerInvariant();

        var path = Path.Combine(AppPaths.FlagsDir, countryCode + ".png");
        if (File.Exists(path)) return Task.FromResult<string?>(path);

        return _requests.GetOrAdd(countryCode, cc => DownloadAsync(cc, path, socksPort));
    }

    private async Task<string?> DownloadAsync(string countryCode, string path, int socksPort)
    {
        try
        {
            var client = GetClient(socksPort);
            var bytes = await client.GetByteArrayAsync($"https://flagcdn.com/w40/{countryCode}.png").ConfigureAwait(false);
            AppPaths.Ensure();
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            File.Move(temp, path, true);
            return path;
        }
        catch
        {
            _requests.TryRemove(countryCode, out _);
            return null;
        }
    }

    private HttpClient GetClient(int socksPort)
    {
        lock (this)
        {
            if (_client == null || _clientPort != socksPort)
            {
                _client?.Dispose();
                _client = new HttpClient(new HttpClientHandler
                {
                    Proxy = new WebProxy($"socks5://127.0.0.1:{socksPort}"),
                    UseProxy = true
                })
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };
                _clientPort = socksPort;
            }
            return _client;
        }
    }
}
