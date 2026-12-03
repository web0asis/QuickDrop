using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuickDrop.Desktop;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;
using Xunit;

namespace QuickDrop.Tests;

public class Milestone6StressTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _dbPath;
    private readonly LocalDb _db;
    private readonly SecurityService _security;
    private readonly ToastService _toast;

    public Milestone6StressTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "QD_Stress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _dbPath = Path.Combine(_testDir, "test.db");
        _db = new LocalDb(_dbPath);
        _security = new SecurityService(_db);
        _toast = new ToastService(_db);
    }

    [Fact]
    public async Task Cancel_MidStream_Deletes_PartFile_Immediately_And_Cleans_OrphanedPartFiles_On_Startup()
    {
        var settings = _db.LoadSettings();
        settings.DownloadFolder = _testDir;
        _db.SaveSettings(settings);

        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transferManager = new TransferManager(_db, relay, lan, _toast);

        var transferId = Guid.NewGuid().ToString();
        var meta = new FileMetaMessage
        {
            TransferId = transferId,
            FileName = "stress_cancel.bin",
            FileSize = 10 * 1024 * 1024, // 10 MB
            TotalChunks = 20,
            ChunkSize = ProtocolConstants.ChunkSize
        };

        // 1. Simulate inbound file meta
        transferManager.HandleIncomingFileMeta(meta, "LAN");

        // 2. Stream chunk 0
        var dummyPayload = new byte[ProtocolConstants.ChunkSize];
        transferManager.HandleIncomingChunk(transferId, 0, dummyPayload, "LAN");

        // Verify .part file exists
        var partFiles = Directory.GetFiles(_testDir, "*.part");
        Assert.Single(partFiles);
        Assert.True(File.Exists(partFiles[0]));

        // 3. Cancel transfer mid-stream
        await transferManager.CancelTransferAsync(transferId);

        // Verify .part file is deleted immediately
        partFiles = Directory.GetFiles(_testDir, "*.part");
        Assert.Empty(partFiles);

        // Verify DB status is Cancelled
        var transfers = _db.GetTransfers();
        var match = transfers.FirstOrDefault(t => t.TransferId == transferId);
        Assert.NotNull(match);
        Assert.Equal("Cancelled", match.Status);

        // 4. Test Orphan .part file cleanup on startup
        var orphanPath = Path.Combine(_testDir, "leftover_orphan.part");
        await File.WriteAllTextAsync(orphanPath, "orphaned bytes from crash");
        Assert.True(File.Exists(orphanPath));

        // Create a new TransferManager instance (which runs CleanupOrphanedPartFiles on init)
        using var newManager = new TransferManager(_db, relay, lan, _toast);
        Assert.False(File.Exists(orphanPath), "Orphaned .part file should be automatically purged on startup");
    }

    [Fact]
    public async Task LargeFile_200MB_Streaming_Over_LanServer_With_Backpressure_And_Sha256_Integrity()
    {
        var settings = _db.LoadSettings();
        settings = _security.EnsureIdentityInitialized(settings);
        settings.DownloadFolder = _testDir;
        settings.LanPort = 48395;
        settings.LanEnabled = true;
        _db.SaveSettings(settings);

        using var relay = new RelayClient(_db);
        await using var lan = new LanServer(_db, _security);
        using var transferManager = new TransferManager(_db, relay, lan, _toast);

        await lan.StartAsync(settings.LanPort);
        Assert.True(lan.IsRunning);

        // 1. Generate 200 MB synthetic file (400 chunks of 512 KB)
        const int totalChunks = 400;
        const int chunkSize = ProtocolConstants.ChunkSize; // 524,288 bytes
        const long totalBytes = (long)totalChunks * chunkSize; // 209,715,200 bytes

        var transferId = Guid.NewGuid().ToString();
        var fileName = "synthetic_200mb.bin";

        // Seeded deterministic buffer for chunk generation & SHA-256 calculation
        byte[] expectedHash;
        using (var sha = SHA256.Create())
        {
            byte[] chunkBuf = new byte[chunkSize];
            for (int i = 0; i < totalChunks; i++)
            {
                // Fill chunk with pattern based on chunk index
                BinaryPrimitives.WriteInt32LittleEndian(chunkBuf.AsSpan(0, 4), i);
                BinaryPrimitives.WriteInt32LittleEndian(chunkBuf.AsSpan(4, 4), ~i);
                sha.TransformBlock(chunkBuf, 0, chunkSize, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            expectedHash = sha.Hash!;
        }

        // 2. Pre-authorize a test device in local DB
        var testDeviceId = "stress-tester-dev";
        var testDeviceToken = "stress-tester-token-1234567890123456";
        _db.AddOrUpdatePairedDevice(new PairedDevice
        {
            DeviceId = testDeviceId,
            DeviceLabel = "Stress Device",
            TokenHash = SecurityService.HashToken(testDeviceToken),
            LastTransport = "LAN",
            FirstPairedAt = DateTime.UtcNow.ToString("o"),
            LastSeenAt = DateTime.UtcNow.ToString("o"),
            IsRevoked = false
        });

        // Connect client WebSocket to LanServer
        using var clientWs = new ClientWebSocket();
        var wsUri = new Uri($"ws://127.0.0.1:{settings.LanPort}/api/pc/{settings.PcId}/ws");
        await clientWs.ConnectAsync(wsUri, CancellationToken.None);
        Assert.Equal(WebSocketState.Open, clientWs.State);

        // Perform client_auth handshake
        var authMsg = new ClientAuthMessage
        {
            DeviceId = testDeviceId,
            DeviceToken = testDeviceToken
        };
        await clientWs.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(authMsg)), WebSocketMessageType.Text, true, CancellationToken.None);

        var authBuf = new byte[1024];
        var authRes = await clientWs.ReceiveAsync(new ArraySegment<byte>(authBuf), CancellationToken.None);
        var authText = Encoding.UTF8.GetString(authBuf, 0, authRes.Count);
        Assert.Contains("client_auth_ok", authText);

        // 3. Send file_meta
        var metaMsg = new FileMetaMessage
        {
            TransferId = transferId,
            FileName = fileName,
            FileSize = totalBytes,
            TotalChunks = totalChunks,
            ChunkSize = chunkSize
        };
        var metaJson = JsonSerializer.Serialize(metaMsg);
        await clientWs.SendAsync(Encoding.UTF8.GetBytes(metaJson), WebSocketMessageType.Text, true, CancellationToken.None);

        // 4. Stream 400 chunks with 40-byte binary header, honoring backpressure
        int latestAck = -1;
        var receiveLoopCts = new CancellationTokenSource();

        // Background loop to read chunk_ack frames from LanServer
        _ = Task.Run(async () =>
        {
            var recvBuf = new byte[4096];
            while (!receiveLoopCts.Token.IsCancellationRequested && clientWs.State == WebSocketState.Open)
            {
                try
                {
                    var result = await clientWs.ReceiveAsync(new ArraySegment<byte>(recvBuf), receiveLoopCts.Token);
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var text = Encoding.UTF8.GetString(recvBuf, 0, result.Count);
                        if (text.Contains("chunk_ack"))
                        {
                            var ack = JsonSerializer.Deserialize<ChunkAckMessage>(text);
                            if (ack != null && ack.TransferId == transferId)
                            {
                                Interlocked.Exchange(ref latestAck, ack.AckedIndex);
                            }
                        }
                    }
                }
                catch { break; }
            }
        });

        byte[] binaryFrame = new byte[ProtocolConstants.BinaryHeaderSize + chunkSize];
        var uuidBytes = Encoding.ASCII.GetBytes(transferId.PadRight(36));
        Array.Copy(uuidBytes, 0, binaryFrame, 0, 36);

        long memBefore = GC.GetTotalMemory(true);

        for (uint c = 0; c < totalChunks; c++)
        {
            // 8-chunk sliding window backpressure check
            var loopStart = Stopwatch.GetTimestamp();
            while (c - Volatile.Read(ref latestAck) > ProtocolConstants.MaxInFlightChunks)
            {
                if (clientWs.State != WebSocketState.Open)
                {
                    throw new InvalidOperationException($"WebSocket disconnected during transfer with state {clientWs.State}");
                }
                if (Stopwatch.GetElapsedTime(loopStart).TotalSeconds > 30)
                {
                    throw new TimeoutException($"Timed out waiting for chunk ACK at chunk {c}, latestAck={Volatile.Read(ref latestAck)}");
                }
                await Task.Delay(5);
            }

            // Write 4-byte chunk index big-endian
            BinaryPrimitives.WriteUInt32BigEndian(binaryFrame.AsSpan(36, 4), c);

            // Populate chunk body
            BinaryPrimitives.WriteInt32LittleEndian(binaryFrame.AsSpan(40, 4), (int)c);
            BinaryPrimitives.WriteInt32LittleEndian(binaryFrame.AsSpan(44, 4), ~(int)c);

            await clientWs.SendAsync(new ArraySegment<byte>(binaryFrame), WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        // 5. Send file_complete
        var completeMsg = new FileCompleteMessage
        {
            TransferId = transferId,
            Success = true
        };
        await clientWs.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(completeMsg)), WebSocketMessageType.Text, true, CancellationToken.None);

        // Wait up to 5 seconds for write & rename completion
        var expectedFile = Path.Combine(_testDir, fileName);
        for (int i = 0; i < 50 && !File.Exists(expectedFile); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(File.Exists(expectedFile), "200 MB file should be assembled and atomically renamed on disk");

        // 6. Verify SHA-256 byte-for-byte integrity
        byte[] actualHash;
        using (var fs = File.OpenRead(expectedFile))
        using (var sha = SHA256.Create())
        {
            actualHash = await sha.ComputeHashAsync(fs);
        }

        Assert.Equal(Convert.ToHexString(expectedHash), Convert.ToHexString(actualHash));

        // 7. Verify RAM Working Set Hygiene: no LOH memory leak
        receiveLoopCts.Cancel();
        if (clientWs.State == WebSocketState.Open)
        {
            try { await clientWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); } catch { }
        }

        App.TrimWorkingSet();
        long memAfter = GC.GetTotalMemory(true);
        var mbDiff = Math.Abs(memAfter - memBefore) / (1024.0 * 1024.0);
        Assert.True(mbDiff < 20.0, $"Memory growth after 200 MB transfer must be flat, was {mbDiff:F2} MB");

        // Clean up 200 MB file
        File.Delete(expectedFile);
    }

    [Fact]
    public void PostImage_MemoryHygiene_ReleasesBitmapReferences_Under_Budget()
    {
        // 1. Generate a synthetic high-resolution image file (~12 MB uncompressed)
        var imgPath = Path.Combine(_testDir, "large_sample_photo.png");

        using (var bmp = new System.Drawing.Bitmap(3500, 2500, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.CornflowerBlue);
                using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.Goldenrod);
                g.FillEllipse(brush, 100, 100, 1500, 1500);
            }
            bmp.Save(imgPath, System.Drawing.Imaging.ImageFormat.Png);
        }

        Assert.True(File.Exists(imgPath));

        // 2. Load into WPF BitmapImage with CacheOption = OnLoad and Freeze()
        var wpfBmp = new System.Windows.Media.Imaging.BitmapImage();
        wpfBmp.BeginInit();
        wpfBmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        wpfBmp.UriSource = new Uri(imgPath);
        wpfBmp.EndInit();
        wpfBmp.Freeze();

        Assert.True(wpfBmp.IsFrozen);
        Assert.Equal(3500, wpfBmp.PixelWidth);

        // 3. Clear reference & trigger hygiene routine
        wpfBmp = null;
        App.TrimWorkingSet();

        var proc = Process.GetCurrentProcess();
        var wsMB = proc.WorkingSet64 / (1024.0 * 1024.0);

        Assert.True(wsMB < 30.0, $"Working set after image disposal ({wsMB:F2} MB) must remain under 30 MB");

        if (File.Exists(imgPath)) File.Delete(imgPath);
    }

    public void Dispose()
    {
        _db?.Dispose();
        try
        {
            if (Directory.Exists(_testDir)) Directory.Delete(_testDir, true);
        }
        catch { }
    }
}
