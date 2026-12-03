using System.Text;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;
using Xunit;

namespace QuickDrop.Tests;

public class HardeningTests : IDisposable
{
    private readonly string _testDir;
    private readonly LocalDb _db;
    private readonly SecurityService _security;
    private readonly ToastService _toast;

    public HardeningTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "QD_Hardening_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _db = new LocalDb(Path.Combine(_testDir, "hardening.db"));
        _security = new SecurityService(_db);

        var settings = _db.LoadSettings();
        settings.DownloadFolder = _testDir;
        settings.NotificationsEnabled = false;
        _db.SaveSettings(settings);

        _toast = new ToastService(_db);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(33)]
    public void GenerateUrlSafeId_ReturnsExactLengthLowercaseHex(int length)
    {
        var id = SecurityService.GenerateUrlSafeId(length);
        Assert.Equal(length, id.Length);
        Assert.Matches("^[0-9a-f]+$", id);
    }

    [Fact]
    public void IsDeviceAuthorized_RejectsWrongTokenAndRevokedDevice()
    {
        var token = "device-secret-token-1234567890";
        _db.AddOrUpdatePairedDevice(new PairedDevice
        {
            DeviceId = "device-1",
            DeviceLabel = "Test Phone",
            TokenHash = SecurityService.HashToken(token),
            LastTransport = "LAN",
            FirstPairedAt = DateTime.UtcNow.ToString("o"),
            LastSeenAt = DateTime.UtcNow.ToString("o"),
            IsRevoked = false
        });

        Assert.True(_db.IsDeviceAuthorized("device-1", token));
        Assert.False(_db.IsDeviceAuthorized("device-1", "wrong-token"));
        Assert.False(_db.IsDeviceAuthorized("missing-device", token));
        Assert.False(_db.IsDeviceAuthorized(null, token));
        Assert.False(_db.IsDeviceAuthorized("device-1", null));

        _db.RevokeDevice("device-1");
        Assert.False(_db.IsDeviceAuthorized("device-1", token));
    }

    [Fact]
    public async Task InboundChunk_OutOfOrder_FailsTransferAndDeletesPartFile()
    {
        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transfers = new TransferManager(_db, relay, lan, _toast);

        var transferId = Guid.NewGuid().ToString();
        var completed = new TaskCompletionSource<string>();
        transfers.TransferCompleted += (tid, status) =>
        {
            if (tid == transferId) completed.TrySetResult(status);
        };

        transfers.HandleIncomingFileMeta(new FileMetaMessage
        {
            TransferId = transferId,
            FileName = "out_of_order.bin",
            FileSize = ProtocolConstants.ChunkSize * 2,
            TotalChunks = 2,
            ChunkSize = ProtocolConstants.ChunkSize
        }, "Internet");

        // Skip chunk 0 and send chunk 1: must be rejected.
        transfers.HandleIncomingChunk(transferId, 1, new byte[ProtocolConstants.ChunkSize], "Internet");

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));        Assert.Equal("Failed", result);
        Assert.Empty(Directory.GetFiles(_testDir, "*.part"));
    }

    [Fact]
    public async Task InboundFile_Sha256Mismatch_FailsTransferAndDeletesFile()
    {
        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transfers = new TransferManager(_db, relay, lan, _toast);

        var transferId = Guid.NewGuid().ToString();
        var payload = Encoding.UTF8.GetBytes("actual-content");
        var wrongHash = new string('0', 64);

        var completed = new TaskCompletionSource<string>();
        transfers.TransferCompleted += (tid, status) =>
        {
            if (tid == transferId) completed.TrySetResult(status);
        };

        transfers.HandleIncomingFileMeta(new FileMetaMessage
        {
            TransferId = transferId,
            FileName = "hash_mismatch.bin",
            FileSize = payload.Length,
            TotalChunks = 1,
            ChunkSize = ProtocolConstants.ChunkSize,
            Sha256 = wrongHash
        }, "Internet");

        transfers.HandleIncomingChunk(transferId, 0, payload, "Internet");
        transfers.HandleFileComplete(new FileCompleteMessage { TransferId = transferId, Success = true }, "Internet");

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));        Assert.Equal("Failed", result);
        Assert.False(File.Exists(Path.Combine(_testDir, "hash_mismatch.bin")));
        Assert.Empty(Directory.GetFiles(_testDir, "*.part"));
    }

    [Fact]
    public async Task InboundFile_ValidSha256_Completes()
    {
        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transfers = new TransferManager(_db, relay, lan, _toast);

        var transferId = Guid.NewGuid().ToString();
        var payload = Encoding.UTF8.GetBytes("verified-content");
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));

        var completed = new TaskCompletionSource<string>();
        transfers.TransferCompleted += (tid, status) =>
        {
            if (tid == transferId) completed.TrySetResult(status);
        };

        transfers.HandleIncomingFileMeta(new FileMetaMessage
        {
            TransferId = transferId,
            FileName = "verified.bin",
            FileSize = payload.Length,
            TotalChunks = 1,
            ChunkSize = ProtocolConstants.ChunkSize,
            Sha256 = hash
        }, "Internet");

        transfers.HandleIncomingChunk(transferId, 0, payload, "Internet");
        transfers.HandleFileComplete(new FileCompleteMessage { TransferId = transferId, Success = true }, "Internet");

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));        Assert.Equal("Completed", result);

        var finalPath = Path.Combine(_testDir, "verified.bin");
        Assert.True(File.Exists(finalPath));
        Assert.Equal(payload, File.ReadAllBytes(finalPath));
    }

    [Fact]
    public async Task InboundEmptyFile_CompletesWithZeroBytes()
    {
        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transfers = new TransferManager(_db, relay, lan, _toast);

        var transferId = Guid.NewGuid().ToString();
        var completed = new TaskCompletionSource<string>();
        transfers.TransferCompleted += (tid, status) =>
        {
            if (tid == transferId) completed.TrySetResult(status);
        };

        transfers.HandleIncomingFileMeta(new FileMetaMessage
        {
            TransferId = transferId,
            FileName = "empty.txt",
            FileSize = 0,
            TotalChunks = 0,
            ChunkSize = ProtocolConstants.ChunkSize
        }, "Internet");

        transfers.HandleFileComplete(new FileCompleteMessage { TransferId = transferId, Success = true }, "Internet");

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));        Assert.Equal("Completed", result);

        var finalPath = Path.Combine(_testDir, "empty.txt");
        Assert.True(File.Exists(finalPath));
        Assert.Equal(0, new FileInfo(finalPath).Length);
    }

    [Fact]
    public void ClearTransfers_DeletesOnlyReceivedFilesInsideDownloadFolder()
    {
        var receivedPath = Path.Combine(_testDir, "received_file.txt");
        var sentPath = Path.Combine(_testDir, "sent_file.txt");
        File.WriteAllText(receivedPath, "received");
        File.WriteAllText(sentPath, "sent");

        _db.AddTransfer(new TransferItem
        {
            TransferId = Guid.NewGuid().ToString(),
            Direction = "Received",
            Kind = "File",
            FileName = "received_file.txt",
            FilePath = receivedPath,
            Status = "Completed"
        });

        _db.AddTransfer(new TransferItem
        {
            TransferId = Guid.NewGuid().ToString(),
            Direction = "Sent",
            Kind = "File",
            FileName = "sent_file.txt",
            FilePath = sentPath,
            Status = "Completed"
        });

        _db.ClearTransfers(deleteFilesFromDisk: true);

        Assert.False(File.Exists(receivedPath), "Received file inside the download folder should be deleted.");
        Assert.True(File.Exists(sentPath), "Sent files must never be deleted by Clear History.");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_testDir, true); } catch { }
    }
}
