using System.Buffers.Binary;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Tests;

public class IntegrationTests : IDisposable
{
    private readonly string _tempFolder;
    private readonly string _tempDbPath;
    private readonly LocalDb _db;
    private readonly SecurityService _security;
    private readonly ToastService _toast;
    private const string BaseUrl = "http://127.0.0.1:8787";

    public IntegrationTests()
    {
        _tempFolder = Path.Combine(Path.GetTempPath(), "QuickDrop_Integration_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempFolder);
        _tempDbPath = Path.Combine(_tempFolder, "integration.db");
        _db = new LocalDb(_tempDbPath);
        _security = new SecurityService(_db);
        _toast = new ToastService(_db);
    }

    [WranglerFact]
    public async Task EndToEnd_RelayClient_ConnectsAndPerformsTransfers()
    {
        // 2. Setup PC Settings
        var hostSecret = "csharp-secret-key-1234567890123456";
        var pcId = SecurityService.DerivePcId(hostSecret);
        var pairTicket = "csharp-ticket-456";

        var settings = new AppSettings
        {
            PcId = pcId,
            PcName = "C# Core Test Station",
            AccentColor = "#0078D4",
            HostSecret = hostSecret,
            PairTicket = pairTicket,
            PairingVersion = 1,
            WorkerBaseUrl = BaseUrl,
            DownloadFolder = _tempFolder,
            NotificationsEnabled = false
        };
        _db.SaveSettings(settings);

        using var relay = new RelayClient(_db, _security);
        await using var lan = new LanServer(_db, _security);
        using var transferManager = new TransferManager(_db, relay, lan, _toast);

        var connectedTcs = new TaskCompletionSource<bool>();
        relay.Connected += () => connectedTcs.TrySetResult(true);

        await relay.StartAsync();
        var connected = await Task.WhenAny(connectedTcs.Task, Task.Delay(5000));
        Assert.True(connected == connectedTcs.Task && (await connectedTcs.Task), "RelayClient should connect to local wrangler dev");

        // 3. Connect a mock Mobile client WebSocket and pair
        using var clientWs = new ClientWebSocket();
        var clientUri = new Uri($"{BaseUrl.Replace("http", "ws")}/api/pc/{pcId}/ws?role=client&pairTicket={pairTicket}");
        await clientWs.ConnectAsync(clientUri, CancellationToken.None);

        // Mobile sends pair_request with RequestId (RelayClient automatically validates and responds via _security)
        var clientReqId = Guid.NewGuid().ToString();
        var pairReq = new PairRequestMessage
        {
            PairTicket = pairTicket,
            DeviceLabel = "Test Android Phone",
            RequestId = clientReqId
        };
        var pairReqBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pairReq, RelayClient.JsonOptions));

        using var ctsPair = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await clientWs.SendAsync(new ArraySegment<byte>(pairReqBytes), WebSocketMessageType.Text, true, ctsPair.Token);

        // Client receives pair_approved
        var buffer = new byte[4096];
        var receiveResult = await clientWs.ReceiveAsync(new ArraySegment<byte>(buffer), ctsPair.Token);
        var responseText = Encoding.UTF8.GetString(buffer, 0, receiveResult.Count);
        var approvedMsg = JsonSerializer.Deserialize<PairApprovedMessage>(responseText, RelayClient.JsonOptions);

        Assert.NotNull(approvedMsg);
        Assert.NotEmpty(approvedMsg.DeviceId);
        Assert.NotEmpty(approvedMsg.DeviceToken);
        Assert.Equal("C# Core Test Station", approvedMsg.PcName);
        Assert.Equal(clientReqId, approvedMsg.RequestId);

        // 4. Test Text Send: Mobile -> PC
        var textTransferId = Guid.NewGuid().ToString();
        var textMsg = new TextSendMessage
        {
            TransferId = textTransferId,
            Text = "Hello from Android integration test!",
            Timestamp = DateTime.UtcNow.ToString("o"),
            SenderLabel = "Test Android Phone"
        };
        var textBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(textMsg));

        var textReceivedTcs = new TaskCompletionSource<TransferItem>();
        transferManager.TransferAdded += (item) =>
        {
            if (item.TransferId == textTransferId) textReceivedTcs.TrySetResult(item);
        };

        await clientWs.SendAsync(new ArraySegment<byte>(textBytes), WebSocketMessageType.Text, true, CancellationToken.None);

        var textFinished = await Task.WhenAny(textReceivedTcs.Task, Task.Delay(5000));
        Assert.True(textFinished == textReceivedTcs.Task);
        var recordedTextItem = await textReceivedTcs.Task;
        Assert.Equal("Hello from Android integration test!", recordedTextItem.TextContent);
        Assert.Null(recordedTextItem.FilePath); // Memory-only rule verified!

        // 5. Test File Transfer: Mobile -> PC (with 40-byte binary chunk header and atomic .part rename)
        var fileTransferId = Guid.NewGuid().ToString();
        var payloadSize = 64 * 1024; // 64 KB
        var filePayload = new byte[payloadSize];
        filePayload[0] = 0xDE;
        filePayload[^1] = 0xAD;

        var fileMeta = new FileMetaMessage
        {
            TransferId = fileTransferId,
            FileName = "integration_test_image.png",
            FileSize = payloadSize,
            MimeType = "image/png",
            TotalChunks = 1,
            ChunkSize = ProtocolConstants.ChunkSize,
            SenderLabel = "Test Android Phone"
        };
        var metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fileMeta));

        var fileCompleteTcs = new TaskCompletionSource<string>();
        transferManager.TransferCompleted += (tid, status) =>
        {
            if (tid == fileTransferId) fileCompleteTcs.TrySetResult(status);
        };

        // Send file_meta
        await clientWs.SendAsync(new ArraySegment<byte>(metaBytes), WebSocketMessageType.Text, true, CancellationToken.None);

        // Send 40-byte binary chunk frame
        var frame = new byte[ProtocolConstants.BinaryHeaderSize + payloadSize];
        Encoding.ASCII.GetBytes(fileTransferId.PadRight(36)[..36]).CopyTo(frame, 0);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(36, 4), 0); // chunkIndex 0
        filePayload.CopyTo(frame, ProtocolConstants.BinaryHeaderSize);

        await clientWs.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary, true, CancellationToken.None);

        // Send file_complete
        var completeMsg = new FileCompleteMessage { TransferId = fileTransferId, Success = true };
        var completeBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(completeMsg));
        await clientWs.SendAsync(new ArraySegment<byte>(completeBytes), WebSocketMessageType.Text, true, CancellationToken.None);

        var fileFinished = await Task.WhenAny(fileCompleteTcs.Task, Task.Delay(5000));
        Assert.True(fileFinished == fileCompleteTcs.Task);
        Assert.Equal("Completed", await fileCompleteTcs.Task);

        // Verify final file exists on disk and .part is deleted (atomic rename verified)
        var finalFile = Path.Combine(_tempFolder, "integration_test_image.png");
        Assert.True(File.Exists(finalFile), "Final file should exist on disk after atomic rename");
        Assert.False(File.Exists(finalFile + ".part"), ".part file should no longer exist");

        var fileData = await File.ReadAllBytesAsync(finalFile);
        Assert.Equal(payloadSize, fileData.Length);
        Assert.Equal(0xDE, fileData[0]);
        Assert.Equal(0xAD, fileData[^1]);

        try
        {
            await clientWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }
        catch { }

        await relay.StopAsync();
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_tempFolder, true); } catch { }
    }
}
