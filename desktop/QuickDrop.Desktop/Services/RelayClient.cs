using System.Buffers;
using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Services;

public class RelayClient : IDisposable, IGuestRelay
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LoopShutdownTimeout = TimeSpan.FromSeconds(3);

    private readonly LocalDb _db;
    private readonly SecurityService? _security;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoopTask;
    private Task? _pingLoopTask;
    private bool _isDisposed;
    private int _reconnectAttempt;
    private bool _isExplicitlyDisconnected;
    private int _connectLoopRunning;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public string? LastError { get; private set; }

    // Events
    public event Action? Connected;
    public event Action<string>? Disconnected;
    public event Action<string>? DevicePaired;
    public event Action<TextSendMessage>? TextMessageReceived;
    public event Action<FileMetaMessage>? FileMetaReceived;
    public event Action<string, uint, ReadOnlyMemory<byte>>? BinaryChunkReceived; // transferId, chunkIndex, payload
    public event Action<ChunkAckMessage>? ChunkAckReceived;
    public event Action<FileCompleteMessage>? FileCompleteReceived;
    public event Action<FileCancelMessage>? FileCancelReceived;
    public event Action<PairRequestMessage>? PairRequestReceived;
    public event Action<PcPullFileMessage>? PullRequestReceived;

    public RelayClient(LocalDb db, SecurityService? security = null)
    {
        _db = db;
        _security = security;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public Task StartAsync()
    {
        _isExplicitlyDisconnected = false;
        return EnsureConnectLoopAsync();
    }

    public async Task StopAsync()
    {
        _isExplicitlyDisconnected = true;
        await DisconnectInternalAsync();
    }

    /// <summary>
    /// Starts the reconnect loop unless one is already running. This prevents the
    /// receive-loop, network-change and power-resume paths from racing each other
    /// and opening duplicate host sockets.
    /// </summary>
    private Task EnsureConnectLoopAsync()
    {
        if (_isDisposed || _isExplicitlyDisconnected) return Task.CompletedTask;
        if (Interlocked.CompareExchange(ref _connectLoopRunning, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                await ConnectWithBackoffAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _connectLoopRunning, 0);
            }
        });
    }

    private async Task ConnectWithBackoffAsync()
    {
        var lifetime = _lifetimeCts.Token;

        while (!_isExplicitlyDisconnected && !_isDisposed)
        {
            try
            {
                var settings = _db.LoadSettings();
                if (settings.PauseReceiving)
                {
                    await Task.Delay(5000, lifetime);
                    continue;
                }

                await ConnectOnceAsync(settings);
                _reconnectAttempt = 0;
                return;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested || _isExplicitlyDisconnected || _isDisposed)
            {
                return;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _reconnectAttempt++;
                int delaySec = _reconnectAttempt switch
                {
                    1 => 1,
                    2 => 2,
                    3 => 5,
                    4 => 15,
                    _ => 30
                };
                SafeDisconnected($"Connection failed: {ex.Message}. Retrying in {delaySec}s...");

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), lifetime);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task ConnectOnceAsync(AppSettings settings)
    {
        await DisconnectInternalAsync();

        if (string.IsNullOrWhiteSpace(settings.HostSecret) || settings.HostSecret.Length < 32)
        {
            throw new InvalidOperationException("Host secret is missing or too short.");
        }
        if (string.IsNullOrWhiteSpace(settings.PcId))
        {
            throw new InvalidOperationException("PC identifier is missing.");
        }

        var baseUrl = (settings.WorkerBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Relay URL must be an absolute http(s) URL.");
        }

        var wsScheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var hostAndPath = baseUrl[(baseUri.Scheme.Length + 3)..]; // strip "http://" / "https://"
        var uri = new Uri($"{wsScheme}://{hostAndPath}/api/pc/{Uri.EscapeDataString(settings.PcId)}/ws?role=host");

        var cts = new CancellationTokenSource();
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Host-Secret", settings.HostSecret);

        _cts = cts;
        _ws = ws;

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _lifetimeCts.Token);
            connectCts.CancelAfter(ConnectTimeout);
            await ws.ConnectAsync(uri, connectCts.Token);
        }
        catch
        {
            if (ReferenceEquals(_ws, ws)) _ws = null;
            if (ReferenceEquals(_cts, cts)) _cts = null;
            try { ws.Dispose(); } catch { }
            cts.Dispose();
            throw;
        }

        LastError = null;

        // Send host_hello to sync identity & device hashes into DO SQLite.
        await SendHostHelloAsync(settings);

        SafeConnected();

        // Start receive and ping loops, bound to this specific socket so a stale
        // loop can never act on a newer connection.
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(ws, cts.Token));
        _pingLoopTask = Task.Run(() => PingLoopAsync(ws, cts.Token));
    }

    public async Task SendHostHelloAsync(AppSettings? settings = null)
    {
        settings ??= _db.LoadSettings();
        var paired = _db.GetPairedDevices(includeRevoked: false);
        var syncItems = paired.Select(p => new PairedDeviceSyncItem
        {
            DeviceId = p.DeviceId,
            DeviceLabel = p.DeviceLabel,
            TokenHash = p.TokenHash
        }).ToList();

        var pairTicketHash = SecurityService.HashToken(settings.PairTicket);

        var hello = new HostHelloMessage
        {
            PcName = settings.PcName,
            AccentColor = settings.AccentColor,
            PairingVersion = settings.PairingVersion,
            PairTicketHash = pairTicketHash,
            PairedDevices = syncItems
        };

        await SendJsonAsync(hello);
    }

    /// <summary>
    /// Background ping loop sending literal UTF-8 "ping" text frames.
    /// Matched with DO setWebSocketAutoResponse("ping", "pong") to avoid DO compute wake.
    /// </summary>
    private async Task PingLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var pingBytes = "ping"u8.ToArray();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            try
            {
                await Task.Delay(20000, ct); // Ping every 20 seconds
                if (ws.State != WebSocketState.Open) break;

                await _sendLock.WaitAsync(ct);
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        await ws.SendAsync(new ArraySegment<byte>(pingBytes), WebSocketMessageType.Text, true, ct);
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { break; }
        }
    }

    /// <summary>
    /// Thread-safe SendAsync for JSON control messages guarded by SemaphoreSlim.
    /// </summary>
    public async Task SendJsonAsync<T>(T message, CancellationToken ct = default) where T : class
    {
        var json = JsonSerializer.Serialize(message, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(ct);
        try
        {
            var ws = _ws;
            if (ws?.State == WebSocketState.Open)
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Thread-safe SendAsync for binary chunks with 40-byte fixed header.
    /// Header layout: 0..35 UUID (ASCII 36B), 36..39 uint32 chunkIndex (big-endian).
    /// </summary>
    public async Task SendBinaryChunkAsync(string transferId, uint chunkIndex, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var totalLength = ProtocolConstants.BinaryHeaderSize + payload.Length;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            // 36 bytes UUID
            var uuidBytes = Encoding.ASCII.GetBytes(transferId.PadRight(36)[..36]);
            Array.Copy(uuidBytes, 0, rented, 0, 36);

            // 4 bytes uint32 big-endian chunkIndex
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(36, 4), chunkIndex);

            // Payload
            payload.Span.CopyTo(rented.AsSpan(ProtocolConstants.BinaryHeaderSize));

            await _sendLock.WaitAsync(ct);
            try
            {
                var ws = _ws;
                if (ws?.State == WebSocketState.Open)
                {
                    await ws.SendAsync(new ArraySegment<byte>(rented, 0, totalLength), WebSocketMessageType.Binary, true, ct);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Reassembles fragmented WebSocket messages without LOH allocations using pooled memory.
    /// </summary>
    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        const int receiveBufferSize = 64 * 1024; // 64 KB buffer
        var buffer = ArrayPool<byte>.Shared.Rent(receiveBufferSize);
        using var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;

                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None)
                                .WaitAsync(LoopShutdownTimeout);
                        }
                        catch { }
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;

                var data = ms.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleTextMessage(data);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinaryMessage(data);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LastError = ex.Message;
            if (!_isExplicitlyDisconnected && !_isDisposed)
            {
                SafeDisconnected(ex.Message);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);

            // Only the loop for the currently-active socket may trigger a reconnect.
            // A replaced/disposed socket must not spawn a duplicate connect loop.
            if (!_isExplicitlyDisconnected && !_isDisposed && ReferenceEquals(ws, _ws))
            {
                _ = EnsureConnectLoopAsync();
            }
        }
    }

    private void HandleTextMessage(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        if (text == "pong") return; // Heartbeat pong response

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            switch (type)
            {
                case "text_send":
                    var txt = JsonSerializer.Deserialize<TextSendMessage>(text, JsonOptions);
                    if (txt != null) SafeInvoke(() => TextMessageReceived?.Invoke(txt));
                    break;

                case "file_meta":
                    var meta = JsonSerializer.Deserialize<FileMetaMessage>(text, JsonOptions);
                    if (meta != null) SafeInvoke(() => FileMetaReceived?.Invoke(meta));
                    break;

                case "chunk_ack":
                    var ack = JsonSerializer.Deserialize<ChunkAckMessage>(text, JsonOptions);
                    if (ack != null) SafeInvoke(() => ChunkAckReceived?.Invoke(ack));
                    break;

                case "file_complete":
                    var complete = JsonSerializer.Deserialize<FileCompleteMessage>(text, JsonOptions);
                    if (complete != null) SafeInvoke(() => FileCompleteReceived?.Invoke(complete));
                    break;

                case "file_cancel":
                    var cancel = JsonSerializer.Deserialize<FileCancelMessage>(text, JsonOptions);
                    if (cancel != null) SafeInvoke(() => FileCancelReceived?.Invoke(cancel));
                    break;

                case "pair_request":
                    var pair = JsonSerializer.Deserialize<PairRequestMessage>(text, JsonOptions);
                    if (pair != null)
                    {
                        SafeInvoke(() => PairRequestReceived?.Invoke(pair));
                        if (_security != null)
                        {
                            _ = HandlePairRequestAsync(pair);
                        }
                    }
                    break;

                case "pc_pull_file":
                    var pull = JsonSerializer.Deserialize<PcPullFileMessage>(text, JsonOptions);
                    if (pull != null) SafeInvoke(() => PullRequestReceived?.Invoke(pull));
                    break;
            }
        }
        catch { }
    }

    private async Task HandlePairRequestAsync(PairRequestMessage req)
    {
        if (_security == null) return;
        try
        {
            var settings = _db.LoadSettings();

            if (_security.ValidatePairTicket(req.PairTicket, settings.PairTicket))
            {
                var approved = _security.ApprovePairRequest(req.DeviceLabel, settings.PcName, settings.AccentColor, "Internet", req.RequestId);
                await SendJsonAsync(approved);
                _security.RotatePairTicket(settings);
                await SendHostHelloAsync(settings);
                SafeInvoke(() => DevicePaired?.Invoke(req.DeviceLabel));
            }
            else
            {
                var rejected = new PairRejectedMessage
                {
                    Reason = "Invalid or expired pairing code. Refresh QR on PC.",
                    Code = "INVALID_TICKET",
                    RequestId = req.RequestId
                };
                await SendJsonAsync(rejected);
            }
        }
        catch
        {
            // Never let a pairing failure tear down the receive loop.
        }
    }

    private void HandleBinaryMessage(byte[] data)
    {
        if (data.Length < ProtocolConstants.BinaryHeaderSize) return;

        try
        {
            // 36 bytes UUID
            var transferId = Encoding.ASCII.GetString(data, 0, 36).Trim();

            // 4 bytes uint32 big-endian chunkIndex
            var chunkIndex = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(36, 4));

            var payload = new ReadOnlyMemory<byte>(data, ProtocolConstants.BinaryHeaderSize, data.Length - ProtocolConstants.BinaryHeaderSize);

            SafeInvoke(() => BinaryChunkReceived?.Invoke(transferId, chunkIndex, payload));
        }
        catch
        {
            // Malformed binary frame - ignore rather than killing the connection.
        }
    }

    private async Task DisconnectInternalAsync()
    {
        var cts = _cts;
        var ws = _ws;
        var receive = _receiveLoopTask;
        var ping = _pingLoopTask;

        _cts = null;
        _ws = null;
        _receiveLoopTask = null;
        _pingLoopTask = null;

        try { cts?.Cancel(); } catch { }

        if (ws != null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None)
                        .WaitAsync(LoopShutdownTimeout);
                }
            }
            catch { }
            finally
            {
                try { ws.Dispose(); } catch { }
            }
        }

        var loopsCompleted = true;
        foreach (var task in new[] { receive, ping })
        {
            if (task == null || task.IsCompleted) continue;
            try
            {
                await task.WaitAsync(LoopShutdownTimeout);
            }
            catch
            {
                loopsCompleted = false;
            }
        }

        // Only dispose the token source once the loops that reference it have stopped.
        if (loopsCompleted)
        {
            try { cts?.Dispose(); } catch { }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable && !IsConnected && !_isExplicitlyDisconnected && !_isDisposed)
        {
            _ = EnsureConnectLoopAsync();
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !IsConnected && !_isExplicitlyDisconnected && !_isDisposed)
        {
            _ = EnsureConnectLoopAsync();
        }
    }

    private void SafeConnected()
    {
        try { Connected?.Invoke(); } catch { }
    }

    private void SafeDisconnected(string message)
    {
        try { Disconnected?.Invoke(message); } catch { }
    }

    private static void SafeInvoke(Action action)
    {
        try { action(); } catch { }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _isExplicitlyDisconnected = true;

        try { _lifetimeCts.Cancel(); } catch { }

        try { _cts?.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _ws = null;

        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        // _sendLock is intentionally not disposed: in-flight sends may still be
        // unwinding on background threads, and disposing it early can throw.
    }
}
