using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TorControl.Services;

public sealed record TorReplyLine(string Code, string Text, string? Data);

public sealed class TorReply
{
    public List<TorReplyLine> Lines { get; } = new();
    public string Code => Lines.Count > 0 ? Lines[^1].Code : "000";
    public bool IsOk => Code == "250";
    public string FirstLine => Lines.Count > 0 ? Lines[0].Text : string.Empty;
    public string Message => string.Join(" ", Lines.Select(l => l.Text));

    public string? GetInfo(string key)
    {
        foreach (var line in Lines)
        {
            if (line.Data != null && line.Text == key)
                return line.Data;
            if (line.Text.StartsWith(key + "=", StringComparison.Ordinal))
                return line.Text[(key.Length + 1)..];
        }
        return null;
    }
}

public sealed class TorControlClient : IAsyncDisposable
{
    private readonly TcpClient _tcp = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentQueue<TaskCompletionSource<TorReply>> _pending = new();
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _readLoop;

    public event Action<TorReply>? EventReceived;
    public event Action? Disconnected;

    public bool IsConnected => _tcp.Connected;

    public async Task ConnectAsync(int port, CancellationToken ct)
    {
        await _tcp.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
        var stream = _tcp.GetStream();
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = false };
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public async Task AuthenticateWithCookieAsync(string cookiePath)
    {
        var cookie = await File.ReadAllBytesAsync(cookiePath).ConfigureAwait(false);
        var reply = await SendAsync("AUTHENTICATE " + Convert.ToHexString(cookie)).ConfigureAwait(false);
        if (!reply.IsOk) throw new InvalidOperationException("Tor control authentication failed: " + reply.Message);
    }

    public async Task<TorReply> SendAsync(string command, TimeSpan? timeout = null)
    {
        if (_writer == null) throw new InvalidOperationException("Not connected.");
        var tcs = new TaskCompletionSource<TorReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _pending.Enqueue(tcs);
            await _writer.WriteLineAsync(command).ConfigureAwait(false);
            await _writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
        return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(60)).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var reply = new TorReply();
        try
        {
            while (true)
            {
                var line = await _reader!.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                if (line.Length < 4) continue;

                var code = line[..3];
                var separator = line[3];
                var text = line[4..];

                if (separator == '+')
                {
                    var data = new StringBuilder();
                    while (true)
                    {
                        var dataLine = await _reader.ReadLineAsync().ConfigureAwait(false);
                        if (dataLine == null || dataLine == ".") break;
                        if (dataLine.StartsWith("..", StringComparison.Ordinal)) dataLine = dataLine[1..];
                        if (data.Length > 0) data.Append('\n');
                        data.Append(dataLine);
                    }
                    reply.Lines.Add(new TorReplyLine(code, text.TrimEnd('='), data.ToString()));
                    continue;
                }

                reply.Lines.Add(new TorReplyLine(code, text, null));
                if (separator == '-') continue;

                var completed = reply;
                reply = new TorReply();

                if (code == "650")
                {
                    try { EventReceived?.Invoke(completed); } catch { }
                }
                else if (_pending.TryDequeue(out var tcs))
                {
                    tcs.TrySetResult(completed);
                }
            }
        }
        catch
        {
        }
        finally
        {
            while (_pending.TryDequeue(out var tcs))
                tcs.TrySetException(new IOException("Tor control connection closed."));
            Disconnected?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _tcp.Close(); } catch { }
        if (_readLoop != null)
        {
            try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _tcp.Dispose();
    }
}
