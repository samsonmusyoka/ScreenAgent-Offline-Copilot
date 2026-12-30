using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;

namespace ScreenAgent.Core.Services;

public sealed class BrowserCommandResult
{
    public bool Success { get; set; }
    public JsonNode? Data { get; set; }
    public string? Error { get; set; }
    public string DataText => Data is null ? string.Empty : Data is JsonValue v && v.TryGetValue<string>(out var s) ? s : Data.ToJsonString();
}

/// <summary>
/// Local-only browser bridge. A loopback TCP listener speaks a minimal RFC 6455 WebSocket protocol
/// (no URL ACL / admin rights needed) so the optional MV3 extension can connect to 127.0.0.1 and pair
/// with the per-install token. No non-loopback socket is ever opened and nothing leaves the machine.
/// </summary>
public sealed class BrowserBridgeService : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BrowserCommandResult>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private Task? _acceptLoop;
    private int _port;
    private int _clientCount;

    public event Action<bool>? ConnectionChanged;
    public event Action<string, JsonNode?>? BrowserEvent;

    public bool IsRunning { get; private set; }
    public bool IsConnected => _client is not null && _clientCount > 0;
    public int Port => _port;
    public int ClientCount => _clientCount;
    public string? LastUrl { get; private set; }
    public string? LastTitle { get; private set; }
    public string? LastSelectedText { get; private set; }
    public string Status { get; private set; } = "Stopped";
    public string Token => _settings.EnsureBrowserBridgeToken();

    public BrowserBridgeService(SettingsService settings, IAppLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task StartAsync(int? port = null, CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);
        var wantedPort = port ?? _settings.Current.BrowserBridgePort;
        if (wantedPort is < 1024 or > 65535) wantedPort = 17373;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, wantedPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
        }
        catch (SocketException)
        {
            // Port busy: fall back to an ephemeral loopback port and persist it so the extension can be repointed.
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                wantedPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _settings.Update(s => s.BrowserBridgePort = wantedPort);
                _logger.Log("WARN", $"Browser bridge port was busy; using loopback port {wantedPort} instead.");
            }
            catch (Exception ex)
            {
                Status = "Failed to start: " + ex.Message;
                _logger.Log("ERROR", "Browser bridge could not start", ex);
                return;
            }
        }
        _port = wantedPort;
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Status = $"Listening on 127.0.0.1:{_port} (waiting for extension)";
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _logger.Log("INFO", $"Browser bridge listening on ws://127.0.0.1:{_port}/ws (token pairing required).");
    }

    public async Task StopAsync()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        DisconnectClient("Bridge stopped");
        var loop = _acceptLoop;
        _acceptLoop = null;
        if (loop is not null)
        {
            try { await Task.WhenAny(loop, Task.Delay(500)).ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
        _cts = null;
        Status = "Stopped";
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { if (ct.IsCancellationRequested) break; _logger.Log("DEBUG", "Bridge accept failed: " + ex.Message); continue; }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var request = await ReadHttpRequestAsync(stream, timeout.Token).ConfigureAwait(false);
            if (request is null) { client.Dispose(); return; }
            var firstLine = request.Split("\r\n", 2)[0];
            var parts = firstLine.Split(' ');
            if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase)) { client.Dispose(); return; }
            var target = parts[1];
            var path = target.Split('?')[0];
            var query = ParseQuery(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty);
            var headers = ParseHeaders(request);

            if (path == "/health")
            {
                await WriteHttpAsync(stream, "200 OK", "application/json", "{\"ok\":true,\"service\":\"ScreenAgent browser bridge\"}", ct).ConfigureAwait(false);
                client.Dispose();
                return;
            }
            if (path != "/ws")
            {
                await WriteHttpAsync(stream, "404 Not Found", "text/plain", "Not found. Connect to /ws with the pairing token.", ct).ConfigureAwait(false);
                client.Dispose();
                return;
            }
            if (!headers.TryGetValue("sec-websocket-key", out var key) || string.IsNullOrWhiteSpace(key))
            {
                await WriteHttpAsync(stream, "400 Bad Request", "text/plain", "Missing Sec-WebSocket-Key.", ct).ConfigureAwait(false);
                client.Dispose();
                return;
            }
            var suppliedToken = query.TryGetValue("token", out var t) ? t : (headers.TryGetValue("x-bridge-token", out var ht) ? ht : string.Empty);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(suppliedToken), Encoding.UTF8.GetBytes(Token)))
            {
                _logger.Log("WARN", "Browser bridge rejected a connection with an invalid pairing token.");
                await WriteHttpAsync(stream, "403 Forbidden", "text/plain", "Invalid pairing token.", ct).ConfigureAwait(false);
                client.Dispose();
                return;
            }

            var accept = ComputeAcceptKey(key.Trim());
            var handshake = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
            var handshakeBytes = Encoding.ASCII.GetBytes(handshake);
            await stream.WriteAsync(handshakeBytes, ct).ConfigureAwait(false);

            // One active extension connection at a time; a newer connection replaces the old one.
            DisconnectClient("Replaced by a newer extension connection");
            _client = client;
            _stream = stream;
            Interlocked.Exchange(ref _clientCount, 1);
            Status = $"Extension connected on 127.0.0.1:{_port}";
            _logger.Log("INFO", "Browser extension connected to the local bridge.");
            ConnectionChanged?.Invoke(true);

            await ReadLoopAsync(stream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            _logger.Log("DEBUG", "Bridge client ended: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(client, _client)) DisconnectClient("Extension disconnected");
            else { try { client.Dispose(); } catch { } }
        }
    }

    private void DisconnectClient(string reason)
    {
        var wasConnected = _client is not null;
        var client = _client;
        _client = null;
        _stream = null;
        Interlocked.Exchange(ref _clientCount, 0);
        try { client?.Dispose(); } catch { }
        foreach (var id in _pending.Keys.ToList())
            if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(new BrowserCommandResult { Success = false, Error = reason });
        if (wasConnected)
        {
            Status = IsRunning ? $"Listening on 127.0.0.1:{_port} (waiting for extension)" : "Stopped";
            _logger.Log("INFO", "Browser extension disconnected: " + reason);
            try { ConnectionChanged?.Invoke(false); } catch { }
        }
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var frame = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (frame is null) break;
            var (opcode, payload) = frame.Value;
            if (opcode == 0x8) break; // close
            if (opcode == 0x9) { await SendRawAsync(stream, EncodeFrame(payload, 0xA), ct).ConfigureAwait(false); continue; } // ping -> pong
            if (opcode == 0xA) continue;
            if (opcode is not (0x1 or 0x2)) continue;
            var text = Encoding.UTF8.GetString(payload);
            HandleMessage(text);
        }
    }

    private void HandleMessage(string text)
    {
        JsonObject? obj;
        try { obj = JsonNode.Parse(text) as JsonObject; }
        catch (Exception) { return; }
        if (obj is null) return;
        var type = obj["type"]?.ToString() ?? string.Empty;
        if (type.Equals("response", StringComparison.OrdinalIgnoreCase))
        {
            var id = obj["id"]?.ToString() ?? string.Empty;
            if (_pending.TryRemove(id, out var tcs))
            {
                tcs.TrySetResult(new BrowserCommandResult
                {
                    Success = obj["ok"] is null || (bool.TryParse(obj["ok"]!.ToString(), out var ok) && ok),
                    Data = obj["data"]?.DeepClone(),
                    Error = obj["error"]?.ToString()
                });
            }
        }
        else if (type.Equals("event", StringComparison.OrdinalIgnoreCase) || type.Equals("hello", StringComparison.OrdinalIgnoreCase))
        {
            var data = obj["data"] as JsonObject ?? obj;
            var url = data["url"]?.ToString();
            var title = data["title"]?.ToString();
            var selection = data["selection"]?.ToString();
            if (!string.IsNullOrWhiteSpace(url)) LastUrl = url;
            if (!string.IsNullOrWhiteSpace(title)) LastTitle = title;
            if (selection is not null) LastSelectedText = selection;
            try { BrowserEvent?.Invoke(obj["event"]?.ToString() ?? type, obj["data"]?.DeepClone()); } catch { }
        }
    }

    /// <summary>Sends a command to the connected extension and awaits its JSON response.</summary>
    public async Task<BrowserCommandResult> SendCommandAsync(string action, JsonObject? args = null, int timeoutMs = 8000, CancellationToken ct = default)
    {
        var stream = _stream;
        if (stream is null || _client is null || _clientCount == 0)
            return new BrowserCommandResult { Success = false, Error = "Browser extension is not connected. Open the extension popup and pair it with this app (port " + _port + ")." };
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<BrowserCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var message = new JsonObject { ["type"] = "command", ["id"] = id, ["action"] = action, ["args"] = args?.DeepClone() ?? new JsonObject() }.ToJsonString();
        try
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try { await stream.WriteAsync(EncodeFrame(Encoding.UTF8.GetBytes(message), 0x1), ct).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            DisconnectClient("Send failed: " + ex.Message);
            return new BrowserCommandResult { Success = false, Error = "Failed to send command: " + ex.Message };
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Clamp(timeoutMs, 500, 60000));
        using var reg = timeout.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending)) pending.TrySetResult(new BrowserCommandResult { Success = false, Error = $"Browser command '{action}' timed out." });
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    public string GetPairingInfo()
    {
        var port = _port > 0 ? _port : _settings.Current.BrowserBridgePort;
        return $"Port: {port}\nToken: {Token}\nWebSocket URL: ws://127.0.0.1:{port}/ws?token={Token}";
    }

    // ---------- Minimal RFC 6455 helpers ----------
    public static string ComputeAcceptKey(string key) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));

    public static byte[] EncodeFrame(byte[] payload, int opcode = 0x1)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(0x80 | (opcode & 0x0F)));
        if (payload.Length < 126) ms.WriteByte((byte)payload.Length);
        else if (payload.Length <= ushort.MaxValue)
        {
            ms.WriteByte(126);
            var len = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)payload.Length);
            ms.Write(len, 0, 2);
        }
        else
        {
            ms.WriteByte(127);
            var len = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(len, (ulong)payload.Length);
            ms.Write(len, 0, 8);
        }
        ms.Write(payload, 0, payload.Length);
        return ms.ToArray();
    }

    public static byte[] EncodeClientFrameForTests(byte[] payload, int opcode = 0x1)
    {
        var mask = new byte[] { 0x12, 0x34, 0x56, 0x78 };
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(0x80 | (opcode & 0x0F)));
        if (payload.Length < 126) ms.WriteByte((byte)(0x80 | payload.Length));
        else
        {
            ms.WriteByte(0x80 | 126);
            var len = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)payload.Length);
            ms.Write(len, 0, 2);
        }
        ms.Write(mask, 0, 4);
        for (var i = 0; i < payload.Length; i++) ms.WriteByte((byte)(payload[i] ^ mask[i % 4]));
        return ms.ToArray();
    }

    private static async Task<(int Opcode, byte[] Payload)?> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[2];
        if (!await ReadExactAsync(stream, header, 2, ct).ConfigureAwait(false)) return null;
        var opcode = header[0] & 0x0F;
        var masked = (header[1] & 0x80) != 0;
        long length = header[1] & 0x7F;
        if (length == 126)
        {
            var ext = new byte[2];
            if (!await ReadExactAsync(stream, ext, 2, ct).ConfigureAwait(false)) return null;
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            var ext = new byte[8];
            if (!await ReadExactAsync(stream, ext, 8, ct).ConfigureAwait(false)) return null;
            length = (long)BinaryPrimitives.ReadUInt64BigEndian(ext);
        }
        if (length < 0 || length > 16 * 1024 * 1024) return null;
        var mask = new byte[4];
        if (masked && !await ReadExactAsync(stream, mask, 4, ct).ConfigureAwait(false)) return null;
        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(stream, payload, (int)length, ct).ConfigureAwait(false)) return null;
        if (masked) for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
        return (opcode, payload);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private static async Task<string?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(1024);
        var one = new byte[1];
        while (buffer.Count < 64 * 1024)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read <= 0) return null;
            buffer.Add(one[0]);
            var n = buffer.Count;
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n')
                return Encoding.ASCII.GetString(buffer.ToArray());
        }
        return null;
    }

    private static Dictionary<string, string> ParseHeaders(string request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = request.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim().ToLowerInvariant()] = lines[i][(colon + 1)..].Trim();
        }
        return headers;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) result[Uri.UnescapeDataString(part)] = string.Empty;
            else result[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return result;
    }

    private static async Task SendRawAsync(NetworkStream stream, byte[] bytes, CancellationToken ct)
    {
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteHttpAsync(NetworkStream stream, string status, string contentType, string body, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }
}
