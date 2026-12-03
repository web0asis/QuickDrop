using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Services;

public class LanServer : IAsyncDisposable
{
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(15);
    private static readonly Regex PcIdRegex = new("^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TransferIdRegex = new("^[A-Za-z0-9._:-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class LanConnection
    {
        public required string Id { get; init; }
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public bool IsAuthenticated { get; set; }
        public string? DeviceId { get; set; }
        public string DeviceLabel { get; set; } = "LAN Device";
    }

    private readonly LocalDb _db;
    private readonly SecurityService _security;
    private WebApplication? _app;
    private int _port;
    private bool _isRunning;
    private readonly ConcurrentDictionary<string, LanConnection> _connections = new();
    private readonly CancellationTokenSource _serverCts = new();

    public bool IsRunning => _isRunning;
    public string? LocalIpAddress { get; private set; }
    public int Port => _port;
    public string? LocalUrl => _isRunning && !string.IsNullOrEmpty(LocalIpAddress) ? $"http://{LocalIpAddress}:{_port}" : null;

    // Events forwarded to TransferManager / UI. The connection id is included so
    // acknowledgements can be routed back to the exact phone that sent the data.
    public event Action<string, TextSendMessage>? TextMessageReceived;
    public event Action<string, FileMetaMessage>? FileMetaReceived;
    public event Action<string, string, uint, ReadOnlyMemory<byte>>? BinaryChunkReceived; // connId, transferId, index, payload
    public event Action<string, ChunkAckMessage>? ChunkAckReceived;
    public event Action<string, FileCompleteMessage>? FileCompleteReceived;
    public event Action<string, FileCancelMessage>? FileCancelReceived;
    public event Action<string, string>? PullRequestReceived; // connId, transferId

    public LanServer(LocalDb db, SecurityService security)
    {
        _db = db;
        _security = security;
        LocalIpAddress = DetectPrimaryLanIp();
    }

    /// <summary>
    /// Detects primary LAN IPv4 address via OS routing table UDP check,
    /// with fallback to active network interfaces for offline Wi-Fi networks.
    /// Avoids WSL, Hyper-V, VirtualBox, and APIPA (169.254.x.x) adapters.
    /// </summary>
    public static string DetectPrimaryLanIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint)
            {
                var ip = endPoint.Address.ToString();
                if (!ip.StartsWith("169.254.") && !IPAddress.IsLoopback(endPoint.Address)) return ip;
            }
        }
        catch { }

        // Fallback 1: search active physical/Wi-Fi operational network interfaces (offline router support)
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                             ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                             ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .Where(ni =>
                {
                    var name = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    return !name.Contains("virtual") &&
                           !name.Contains("hyper-v") &&
                           !name.Contains("vethernet") &&
                           !name.Contains("wsl");
                });

            foreach (var ni in interfaces)
            {
                var props = ni.GetIPProperties();
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(addr.Address) &&
                        !addr.Address.ToString().StartsWith("169.254."))
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }
        catch { }

        // Fallback 2: search active operational interfaces via DNS
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ip) &&
                    !ip.ToString().StartsWith("169.254."))
                {
                    return ip.ToString();
                }
            }
        }
        catch { }

        return "127.0.0.1";
    }

    /// <summary>
    /// Lazy-starts the embedded Kestrel server only when LAN mode is actively enabled.
    /// </summary>
    public async Task StartAsync(int port = 48290)
    {
        if (_isRunning) return;
        _port = port;
        LocalIpAddress = DetectPrimaryLanIp();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders(); // Disable logging to keep memory minimal

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Any, _port);
        });

        var app = builder.Build();
        _app = app;

        // Security headers for every response (static PWA assets, API, errors).
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers["Content-Security-Policy"] =
                    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                    "img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self' ws: wss:; " +
                    "font-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=()";
                return Task.CompletedTask;
            });
            await next();
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });

        // Locate PWA static assets folder
        var pwaDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pwa");
        if (!Directory.Exists(pwaDir) || Directory.GetFiles(pwaDir).Length == 0)
        {
            // Development fallback to worker/src/pwa
            var devPwa = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "worker", "src", "pwa"));
            if (Directory.Exists(devPwa) && Directory.GetFiles(devPwa).Length > 0)
            {
                pwaDir = devPwa;
            }
            else
            {
                // Isolated executable fallback: extract embedded PWA assets to the data directory.
                var localAppPwa = QuickDrop.Desktop.Data.AppPaths.PwaDirectory;
                ExtractEmbeddedPwaAssets(localAppPwa);
                pwaDir = localAppPwa;
            }
        }

        if (Directory.Exists(pwaDir))
        {
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = new PhysicalFileProvider(pwaDir)
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(pwaDir),
                ServeUnknownFileTypes = true
            });
        }

        // Multi-PC Status Check endpoint: POST /api/status (Local LAN fallback).
        // Credentials are verified against the local device table; the PC name and
        // accent colour are only disclosed to an authenticated device.
        app.MapPost("/api/status", async (HttpContext context) =>
        {
            var settings = _db.LoadSettings();
            var authValid = false;

            try
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.Body);
                if (doc.RootElement.TryGetProperty("pcs", out var pcs) && pcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pcs.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var pid = item.TryGetProperty("pcId", out var p) ? p.GetString() : null;
                        var did = item.TryGetProperty("deviceId", out var d) ? d.GetString() : null;
                        var tok = item.TryGetProperty("deviceToken", out var t) ? t.GetString() : null;

                        if (string.Equals(pid, settings.PcId, StringComparison.OrdinalIgnoreCase) &&
                            _db.IsDeviceAuthorized(did, tok))
                        {
                            authValid = true;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Malformed body -> unauthenticated status only.
            }

            var status = new
            {
                statuses = new Dictionary<string, object>
                {
                    [settings.PcId] = new
                    {
                        online = true,
                        pcName = authValid ? settings.PcName : "QuickDrop PC",
                        accentColor = authValid ? settings.AccentColor : "#0078D4",
                        authValid
                    }
                }
            };
            await context.Response.WriteAsJsonAsync(status);
        });

        // Local WebSocket Upgrade Endpoint: /api/pc/{pcId}/ws
        app.Map("/api/pc/{pcId}/ws", async (HttpContext context, string pcId) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }

            if (!PcIdRegex.IsMatch(pcId))
            {
                context.Response.StatusCode = 404;
                return;
            }

            var settings = _db.LoadSettings();
            if (!string.Equals(pcId, settings.PcId, StringComparison.OrdinalIgnoreCase))
            {
                // Do not confirm or serve rooms for other PC identifiers.
                context.Response.StatusCode = 404;
                return;
            }

            // Legacy query-string credentials are never accepted on LAN.
            if (context.Request.Query.ContainsKey("deviceId") ||
                context.Request.Query.ContainsKey("deviceToken"))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Credentials must be sent in the client_auth message.");
                return;
            }

            using var ws = await context.WebSockets.AcceptWebSocketAsync();
            var connection = new LanConnection
            {
                Id = Guid.NewGuid().ToString("N"),
                Socket = ws
            };
            _connections[connection.Id] = connection;

            try
            {
                await HandleClientWebSocketAsync(connection, settings);
            }
            finally
            {
                _connections.TryRemove(connection.Id, out _);
                connection.SendLock.Dispose();
            }
        });

        try
        {
            await app.StartAsync(_serverCts.Token);
            _isRunning = true;
        }
        catch
        {
            _isRunning = false;
            try { await app.DisposeAsync(); } catch { }
            _app = null;
        }
    }

    private async Task HandleClientWebSocketAsync(LanConnection connection, AppSettings settings)
    {
        var ws = connection.Socket;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var ms = new MemoryStream();
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(_serverCts.Token);
        authCts.CancelAfter(AuthTimeout);

        try
        {
            while (ws.State == WebSocketState.Open && !_serverCts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), authCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buffer, 0, result.Count);

                    if (ms.Length > 2 * 1024 * 1024)
                    {
                        await CloseAsync(connection, WebSocketCloseStatus.MessageTooBig, "Message too large");
                        return;
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;

                var data = ms.ToArray();

                if (!connection.IsAuthenticated)
                {
                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Authentication required");
                        return;
                    }

                    if (!await TryHandlePreAuthMessageAsync(connection, data, settings))
                    {
                        return;
                    }

                    // Authentication succeeded: disarm the handshake timeout.
                    try { authCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch { }
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    await HandleTextMessageAsync(connection, data);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinaryMessage(connection, data);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!connection.IsAuthenticated && !_serverCts.IsCancellationRequested)
            {
                await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Authentication timeout");
            }
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// First frame must be either client_auth (existing paired device) or pair_request
    /// (ticket-based pairing). Everything else is rejected before any data is processed.
    /// </summary>
    private async Task<bool> TryHandlePreAuthMessageAsync(LanConnection connection, byte[] data, AppSettings settings)
    {
        string text;
        try
        {
            text = Encoding.UTF8.GetString(data);
        }
        catch
        {
            await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Invalid handshake");
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch
        {
            await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Invalid handshake");
            return false;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            {
                await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Invalid handshake");
                return false;
            }

            var type = typeProp.GetString();

            if (type == "client_auth")
            {
                var deviceId = doc.RootElement.TryGetProperty("deviceId", out var d) ? d.GetString() : null;
                var deviceToken = doc.RootElement.TryGetProperty("deviceToken", out var t) ? t.GetString() : null;

                if (!_db.IsDeviceAuthorized(deviceId, deviceToken))
                {
                    await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Unauthorized");
                    return false;
                }

                connection.IsAuthenticated = true;
                connection.DeviceId = deviceId;
                connection.DeviceLabel = "LAN Device";

                var ok = new ClientAuthOkMessage();
                await SendJsonToConnectionAsync(connection.Id, ok);
                return true;
            }

            if (type == "pair_request")
            {
                PairRequestMessage? pair;
                try
                {
                    pair = JsonSerializer.Deserialize<PairRequestMessage>(text, RelayClient.JsonOptions);
                }
                catch
                {
                    pair = null;
                }

                if (pair == null ||
                    string.IsNullOrEmpty(pair.PairTicket) ||
                    pair.PairTicket.Length > 256 ||
                    !_security.ValidatePairTicket(pair.PairTicket, settings.PairTicket))
                {
                    var rejected = new PairRejectedMessage
                    {
                        Reason = "Invalid or expired pairing code. Refresh QR on PC.",
                        Code = "INVALID_TICKET",
                        RequestId = pair?.RequestId
                    };
                    await SendJsonToConnectionAsync(connection.Id, rejected);
                    await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Pairing rejected");
                    return false;
                }

                var approved = _security.ApprovePairRequest(
                    pair.DeviceLabel,
                    settings.PcName,
                    settings.AccentColor,
                    "LAN",
                    pair.RequestId);

                connection.IsAuthenticated = true;
                connection.DeviceId = approved.DeviceId;
                connection.DeviceLabel = string.IsNullOrWhiteSpace(pair.DeviceLabel) ? "LAN Device" : pair.DeviceLabel;

                await SendJsonToConnectionAsync(connection.Id, approved);
                return true;
            }

            await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Authentication required");
            return false;
        }
    }

    private async Task HandleTextMessageAsync(LanConnection connection, byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);

        if (text == "ping")
        {
            var pong = "pong"u8.ToArray();
            await SendRawAsync(connection, pong, WebSocketMessageType.Text);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch
        {
            return;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            switch (type)
            {
                case "text_send":
                    var txt = SafeDeserialize<TextSendMessage>(text);
                    if (txt != null && IsValidTextMessage(txt))
                    {
                        TextMessageReceived?.Invoke(connection.Id, txt);
                    }
                    break;

                case "file_meta":
                    var meta = SafeDeserialize<FileMetaMessage>(text);
                    if (meta != null && IsValidFileMeta(meta))
                    {
                        FileMetaReceived?.Invoke(connection.Id, meta);
                    }
                    break;

                case "chunk_ack":
                    var ack = SafeDeserialize<ChunkAckMessage>(text);
                    if (ack != null && IsValidTransferId(ack.TransferId))
                    {
                        ChunkAckReceived?.Invoke(connection.Id, ack);
                    }
                    break;

                case "file_complete":
                    var complete = SafeDeserialize<FileCompleteMessage>(text);
                    if (complete != null && IsValidTransferId(complete.TransferId))
                    {
                        FileCompleteReceived?.Invoke(connection.Id, complete);
                    }
                    break;

                case "file_cancel":
                    var cancel = SafeDeserialize<FileCancelMessage>(text);
                    if (cancel != null && IsValidTransferId(cancel.TransferId))
                    {
                        FileCancelReceived?.Invoke(connection.Id, cancel);
                    }
                    break;

                case "pc_pull_file":
                    var pull = SafeDeserialize<PcPullFileMessage>(text);
                    if (pull != null && IsValidTransferId(pull.TransferId))
                    {
                        PullRequestReceived?.Invoke(connection.Id, pull.TransferId);
                    }
                    break;
            }
        }
    }

    private void HandleBinaryMessage(LanConnection connection, byte[] data)
    {
        if (data.Length < ProtocolConstants.BinaryHeaderSize) return;
        if (data.Length > ProtocolConstants.BinaryHeaderSize + ProtocolConstants.ChunkSize) return;

        var transferId = Encoding.ASCII.GetString(data, 0, 36).Trim();
        if (!IsValidTransferId(transferId)) return;

        var chunkIndex = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(36, 4));
        var payload = new ReadOnlyMemory<byte>(data, ProtocolConstants.BinaryHeaderSize, data.Length - ProtocolConstants.BinaryHeaderSize);
        BinaryChunkReceived?.Invoke(connection.Id, transferId, chunkIndex, payload);
    }

    private static T? SafeDeserialize<T>(string text) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, RelayClient.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidTransferId(string? id) =>
        !string.IsNullOrEmpty(id) && TransferIdRegex.IsMatch(id);

    private static bool IsValidTextMessage(TextSendMessage msg) =>
        IsValidTransferId(msg.TransferId) &&
        msg.Text.Length <= 1_000_000 &&
        (msg.SenderLabel?.Length ?? 0) <= 80 &&
        (msg.Timestamp?.Length ?? 0) <= 64;

    private static bool IsValidFileMeta(FileMetaMessage meta)
    {
        if (!IsValidTransferId(meta.TransferId)) return false;
        if (string.IsNullOrEmpty(meta.FileName) || meta.FileName.Length > 255) return false;
        if (meta.FileSize < 0 || meta.FileSize > 100L * 1024 * 1024 * 1024) return false;
        if (meta.TotalChunks < 0 || meta.TotalChunks > 1_000_000) return false;
        if ((long)meta.TotalChunks != (meta.FileSize + ProtocolConstants.ChunkSize - 1) / ProtocolConstants.ChunkSize) return false;
        if (meta.ChunkSize != ProtocolConstants.ChunkSize) return false;
        if ((meta.MimeType?.Length ?? 0) > 128) return false;
        if ((meta.SenderLabel?.Length ?? 0) > 80) return false;
        return true;
    }

    private async Task SendRawAsync(LanConnection connection, byte[] bytes, WebSocketMessageType type)
    {
        if (connection.Socket.State != WebSocketState.Open) return;

        await connection.SendLock.WaitAsync();
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
            {
                await connection.Socket.SendAsync(new ArraySegment<byte>(bytes), type, true, CancellationToken.None);
            }
        }
        catch { }
        finally
        {
            connection.SendLock.Release();
        }
    }

    public async Task SendJsonToConnectionAsync<T>(string connectionId, T message) where T : class
    {
        if (!_connections.TryGetValue(connectionId, out var connection)) return;
        var json = JsonSerializer.Serialize(message, RelayClient.JsonOptions);
        await SendRawAsync(connection, Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);
    }

    public async Task SendBinaryChunkToConnectionAsync(string connectionId, string transferId, uint chunkIndex, ReadOnlyMemory<byte> payload)
    {
        if (!_connections.TryGetValue(connectionId, out var connection)) return;
        if (!IsValidTransferId(transferId)) return;
        if (payload.Length > ProtocolConstants.ChunkSize) return;

        var totalLength = ProtocolConstants.BinaryHeaderSize + payload.Length;
        var rented = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            var uuidBytes = Encoding.ASCII.GetBytes(transferId.PadRight(36)[..36]);
            Array.Copy(uuidBytes, 0, rented, 0, 36);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(36, 4), chunkIndex);
            payload.Span.CopyTo(rented.AsSpan(ProtocolConstants.BinaryHeaderSize));

            await connection.SendLock.WaitAsync();
            try
            {
                if (connection.Socket.State == WebSocketState.Open)
                {
                    await connection.Socket.SendAsync(
                        new ArraySegment<byte>(rented, 0, totalLength),
                        WebSocketMessageType.Binary,
                        true,
                        CancellationToken.None);
                }
            }
            catch { }
            finally
            {
                connection.SendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Broadcasts a message to authenticated LAN clients only.
    /// </summary>
    public async Task BroadcastJsonAsync<T>(T message) where T : class
    {
        var json = JsonSerializer.Serialize(message, RelayClient.JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        foreach (var connection in _connections.Values)
        {
            if (!connection.IsAuthenticated) continue;
            await SendRawAsync(connection, bytes, WebSocketMessageType.Text);
        }
    }

    private async Task CloseAsync(LanConnection connection, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
            {
                await connection.Socket.CloseAsync(status, reason, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch { }
    }

    /// <summary>
    /// Cleanly stops and disposes Kestrel when LAN mode is disabled to free memory.
    /// </summary>
    public async Task StopAsync()
    {
        if (!_isRunning || _app == null) return;

        try { _serverCts.Cancel(); } catch { }

        foreach (var connection in _connections.Values)
        {
            await CloseAsync(connection, WebSocketCloseStatus.NormalClosure, "LAN server stopping");
        }
        _connections.Clear();

        try
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        catch { }
        finally
        {
            _app = null;
            _isRunning = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _serverCts.Dispose();
    }

    /// <summary>
    /// Extracts embedded PWA static assets when running as an isolated executable without repo files.
    /// </summary>
    public static void ExtractEmbeddedPwaAssets(string targetDir)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
            var asm = typeof(LanServer).Assembly;
            var names = asm.GetManifestResourceNames();
            foreach (var name in names)
            {
                const string prefix = "EmbeddedPwa.";
                var idx = name.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var filename = name[(idx + prefix.Length)..];
                    var destPath = Path.Combine(targetDir, filename);
                    using var resStream = asm.GetManifestResourceStream(name);
                    if (resStream != null)
                    {
                        using var ms = new MemoryStream();
                        resStream.CopyTo(ms);
                        var bytes = ms.ToArray();
                        var needsWrite = !File.Exists(destPath) || !File.ReadAllBytes(destPath).AsSpan().SequenceEqual(bytes);
                        if (needsWrite)
                        {
                            File.WriteAllBytes(destPath, bytes);
                        }
                    }
                }
            }
        }
        catch { }
    }
}
