using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace TorControl.Services;

public sealed record ConnectionTestResult(bool IsTor, string Address, long Milliseconds);

public static class ConnectionTester
{
    private const string CheckUrl = "https://check.torproject.org/api/ip";

    public static async Task<ConnectionTestResult> RunAsync(int socksPort, CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{socksPort}"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(30)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };

        var watch = Stopwatch.StartNew();
        var body = await http.GetStringAsync(CheckUrl, ct).ConfigureAwait(false);
        watch.Stop();

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var isTor = root.TryGetProperty("IsTor", out var flag) && flag.ValueKind == JsonValueKind.True;
        var address = root.TryGetProperty("IP", out var ip) ? ip.GetString() ?? string.Empty : string.Empty;
        return new ConnectionTestResult(isTor, address, watch.ElapsedMilliseconds);
    }
}
