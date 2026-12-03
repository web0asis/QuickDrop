using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Services;

public class ActiveInboundFile : IDisposable
{
    public string TransferId { get; set; } = string.Empty;
    public string SafeFileName { get; set; } = string.Empty;
    public string FinalFilePath { get; set; } = string.Empty;
    public string PartFilePath { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public int TotalChunks { get; set; }
    public string MimeType { get; set; } = "application/octet-stream";
    public string DeviceLabel { get; set; } = "Phone";
    public string Transport { get; set; } = "Internet";
    public string? ConnectionId { get; set; }
    public string? ExpectedSha256 { get; set; }
    public FileStream? Stream { get; set; }
    public IncrementalHash? Hasher { get; set; }
    public int ReceivedChunks { get; set; }
    public long ReceivedBytes { get; set; }
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    public void Dispose()
    {
        Stream?.Dispose();
        Stream = null;
        Hasher?.Dispose();
        Hasher = null;
    }
}

public class TransferManager : IDisposable
{
    private const long MaxFileSize = 100L * 1024 * 1024 * 1024; // 100 GB
    private static readonly TimeSpan InboundIdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly Regex TransferIdRegex = new("^[A-Za-z0-9._:-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Regex = new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly LocalDb _db;
    private readonly RelayClient _relay;
    private readonly LanServer _lan;
    private readonly ToastService _toast;
    private readonly ConcurrentDictionary<string, ActiveInboundFile> _inboundFiles = new();
    private readonly ConcurrentDictionary<string, string> _offeredFiles = new(); // transferId -> filePath
    private readonly ConcurrentDictionary<string, Action<int>> _pendingAckCallbacks = new();
    private readonly System.Threading.Timer _inboundSweepTimer;

    public event Action<TransferItem>? TransferAdded;
    public event Action<string, int, long>? TransferProgress; // transferId, percent, bytes
    public event Action<string, string>? TransferCompleted; // transferId, status

    public TransferManager(LocalDb db, RelayClient relay, LanServer lan, ToastService toast)
    {
        _db = db;
        _relay = relay;
        _lan = lan;
        _toast = toast;

        // Wire Relay Events
        _relay.TextMessageReceived += (msg) => HandleIncomingText(msg, "Internet");
        _relay.FileMetaReceived += (meta) => HandleIncomingFileMeta(meta, "Internet");
        _relay.BinaryChunkReceived += (tid, idx, payload) => HandleIncomingChunk(tid, idx, payload, "Internet");
        _relay.FileCompleteReceived += (comp) => HandleFileComplete(comp, "Internet");
        _relay.FileCancelReceived += (canc) => HandleFileCancel(canc);
        _relay.ChunkAckReceived += (ack) => HandleChunkAck(ack);
        _relay.PullRequestReceived += (pull) => _ = HandlePullRequestAsync(pull.TransferId);

        // Wire LAN Events
        _lan.TextMessageReceived += (_, msg) => HandleIncomingText(msg, "LAN");
        _lan.FileMetaReceived += (connId, meta) => HandleIncomingFileMeta(meta, "LAN", connId);
        _lan.BinaryChunkReceived += (connId, tid, idx, payload) => HandleIncomingChunk(tid, idx, payload, "LAN", connId);
        _lan.FileCompleteReceived += (connId, comp) => HandleFileComplete(comp, "LAN", connId);
        _lan.FileCancelReceived += (_, canc) => HandleFileCancel(canc);
        _lan.ChunkAckReceived += (_, ack) => HandleChunkAck(ack);
        _lan.PullRequestReceived += (connId, tid) => _ = HandlePullRequestAsync(tid, connId);

        // Clean up orphaned .part files on startup
        CleanupOrphanedPartFiles();

        _inboundSweepTimer = new System.Threading.Timer(_ => SweepStaleInboundTransfers(), null, 60_000, 60_000);
    }

    public void RegisterOfferedFile(string transferId, string filePath)
    {
        _offeredFiles[transferId] = filePath;
    }

    public async Task CancelTransferAsync(string transferId)
    {
        var cancelMsg = new FileCancelMessage
        {
            TransferId = transferId,
            Reason = "User cancelled"
        };

        if (_inboundFiles.TryRemove(transferId, out var file))
        {
            file.Dispose();
            if (File.Exists(file.PartFilePath))
            {
                try { File.Delete(file.PartFilePath); } catch { }
            }

            if (file.Transport == "LAN" && !string.IsNullOrEmpty(file.ConnectionId))
            {
                await _lan.SendJsonToConnectionAsync(file.ConnectionId, cancelMsg);
            }
            else if (file.Transport == "LAN")
            {
                await _lan.BroadcastJsonAsync(cancelMsg);
            }
            else
            {
                await _relay.SendJsonAsync(cancelMsg);
            }
        }
        else
        {
            _offeredFiles.TryRemove(transferId, out _);
            _pendingAckCallbacks.TryRemove(transferId, out _);
            try
            {
                await _relay.SendJsonAsync(cancelMsg);
                if (_lan.IsRunning) await _lan.BroadcastJsonAsync(cancelMsg);
            }
            catch { }
        }

        _db.UpdateTransferStatus(transferId, "Cancelled");
        TransferCompleted?.Invoke(transferId, "Cancelled");
    }

    /// <summary>
    /// Safe Filename Sanitization:
    /// - Strips invalid path characters
    /// - Guards against path traversal (..)
    /// - Guards against Windows reserved device names (CON, PRN, AUX, NUL, COM1..9, LPT1..9)
    /// - Auto-deduplicates collisions: file.ext -> file (1).ext
    /// </summary>
    public static string SanitizeFileName(string rawName, string targetDirectory)
    {
        var clean = Path.GetFileName(rawName.Trim());

        // Strip invalid characters: <>:"/\|?*
        var invalidChars = Path.GetInvalidFileNameChars();
        clean = new string(clean.Where(c => !invalidChars.Contains(c)).ToArray());

        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = "download_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        }

        // Check Windows reserved device names
        var nameWithoutExt = Path.GetFileNameWithoutExtension(clean);
        var ext = Path.GetExtension(clean);
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

        if (reserved.Contains(nameWithoutExt.ToUpperInvariant()))
        {
            nameWithoutExt += "_file";
            clean = nameWithoutExt + ext;
        }

        // Auto-deduplicate collisions
        var candidate = Path.Combine(targetDirectory, clean);
        int counter = 1;
        while (File.Exists(candidate))
        {
            clean = $"{nameWithoutExt} ({counter}){ext}";
            candidate = Path.Combine(targetDirectory, clean);
            counter++;
        }

        return clean;
    }

    /// <summary>
    /// Ensures target download folder exists, supporting daily subfolders if configured.
    /// </summary>
    public string GetEffectiveDownloadFolder()
    {
        var settings = _db.LoadSettings();
        var baseFolder = settings.DownloadFolder;
        if (settings.DailySubfolders)
        {
            var daily = DateTime.Now.ToString("yyyy-MM-dd");
            baseFolder = Path.Combine(baseFolder, daily);
        }
        Directory.CreateDirectory(baseFolder);
        return baseFolder;
    }

    /// <summary>
    /// Cleans up any orphaned .part files on startup.
    /// </summary>
    private void CleanupOrphanedPartFiles()
    {
        try
        {
            var settings = _db.LoadSettings();
            if (Directory.Exists(settings.DownloadFolder))
            {
                foreach (var part in Directory.GetFiles(settings.DownloadFolder, "*.part", SearchOption.AllDirectories))
                {
                    try { File.Delete(part); } catch { }
                }
            }
        }
        catch { }
    }

    // --- Inbound Handlers ---

    private void HandleIncomingText(TextSendMessage msg, string transport)
    {
        if (!IsValidTransferId(msg.TransferId)) return;
        if (msg.Text.Length > 1_000_000) return;

        var item = new TransferItem
        {
            TransferId = msg.TransferId,
            Direction = "Received",
            Kind = "Text",
            DeviceLabel = string.IsNullOrEmpty(msg.SenderLabel) ? "Phone" : msg.SenderLabel,
            Transport = transport,
            TextContent = msg.Text,
            FilePath = null, // Strictly NULL: NEVER auto-saved as a file!
            Status = "Completed",
            CreatedAt = string.IsNullOrEmpty(msg.Timestamp) ? DateTime.UtcNow.ToString("o") : msg.Timestamp
        };

        _db.AddTransfer(item);
        TransferAdded?.Invoke(item);

        var settings = _db.LoadSettings();
        if (settings.AutoCopyText)
        {
            try
            {
                System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                {
                    System.Windows.Clipboard.SetText(msg.Text);
                });
            }
            catch { }
        }

        if (settings.NotificationsEnabled)
        {
            _toast.ShowTextToast(item.DeviceLabel, msg.Text, msg.TransferId);
        }
    }

    public void HandleIncomingFileMeta(FileMetaMessage meta, string transport, string? connectionId = null)
    {
        if (!IsValidInboundMeta(meta))
        {
            return;
        }

        // A repeated transfer id must never overwrite an in-flight stream.
        if (_inboundFiles.TryRemove(meta.TransferId, out var existing))
        {
            existing.Dispose();
            try { if (File.Exists(existing.PartFilePath)) File.Delete(existing.PartFilePath); } catch { }
        }

        var targetFolder = GetEffectiveDownloadFolder();
        var safeFileName = SanitizeFileName(meta.FileName, targetFolder);
        var finalPath = Path.Combine(targetFolder, safeFileName);
        var partPath = finalPath + ".part";

        // Open .part file stream for atomic writing
        var stream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);

        var inbound = new ActiveInboundFile
        {
            TransferId = meta.TransferId,
            SafeFileName = safeFileName,
            FinalFilePath = finalPath,
            PartFilePath = partPath,
            FileSize = meta.FileSize,
            TotalChunks = meta.TotalChunks,
            MimeType = string.IsNullOrEmpty(meta.MimeType) ? "application/octet-stream" : meta.MimeType,
            DeviceLabel = string.IsNullOrEmpty(meta.SenderLabel) ? "Phone" : meta.SenderLabel,
            Transport = transport,
            ConnectionId = connectionId,
            ExpectedSha256 = string.IsNullOrEmpty(meta.Sha256) ? null : meta.Sha256.ToLowerInvariant(),
            Stream = stream,
            Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
            ReceivedChunks = 0,
            ReceivedBytes = 0,
            LastActivityUtc = DateTime.UtcNow
        };

        _inboundFiles[meta.TransferId] = inbound;

        var kind = IsImageExtension(safeFileName) ? "Image" : "File";
        var item = new TransferItem
        {
            TransferId = meta.TransferId,
            Direction = "Received",
            Kind = kind,
            DeviceLabel = inbound.DeviceLabel,
            Transport = transport,
            FileName = safeFileName,
            FilePath = finalPath,
            FileSize = meta.FileSize,
            MimeType = inbound.MimeType,
            Status = "InProgress",
            CreatedAt = DateTime.UtcNow.ToString("o")
        };

        _db.AddTransfer(item);
        TransferAdded?.Invoke(item);
    }

    public void HandleIncomingChunk(string transferId, uint chunkIndex, ReadOnlyMemory<byte> payload, string transport, string? connectionId = null)
    {
        if (!_inboundFiles.TryGetValue(transferId, out var file)) return;
        if (connectionId != null && !string.Equals(file.ConnectionId, connectionId, StringComparison.Ordinal)) return;

        lock (file)
        {
            if (file.Stream == null) return;

            // Reject out-of-order/duplicate chunks and any data that would exceed
            // the declared size. This prevents corrupt or truncated files.
            if (chunkIndex != (uint)file.ReceivedChunks)
            {
                FailInboundTransfer(file, "Unexpected chunk order");
                return;
            }
            if (payload.Length > ProtocolConstants.ChunkSize ||
                file.ReceivedBytes + payload.Length > file.FileSize)
            {
                FailInboundTransfer(file, "Chunk size exceeds declared file size");
                return;
            }

            try
            {
                file.Stream.Write(payload.Span);
                file.Hasher?.AppendData(payload.Span);
            }
            catch
            {
                FailInboundTransfer(file, "Disk write failed");
                return;
            }

            file.ReceivedBytes += payload.Length;
            file.ReceivedChunks++;
            file.LastActivityUtc = DateTime.UtcNow;

            var percent = (int)Math.Min(100, (file.ReceivedBytes * 100) / Math.Max(1, file.FileSize));
            TransferProgress?.Invoke(transferId, percent, file.ReceivedBytes);

            // Backpressure: emit chunk_ack every 4 chunks or on final chunk
            if (file.ReceivedChunks % ProtocolConstants.AckInterval == 0 || file.ReceivedChunks >= file.TotalChunks)
            {
                var ack = new ChunkAckMessage
                {
                    TransferId = transferId,
                    AckedIndex = (int)chunkIndex,
                    WindowSize = ProtocolConstants.MaxInFlightChunks
                };

                if (transport == "LAN" && !string.IsNullOrEmpty(file.ConnectionId))
                {
                    _ = _lan.SendJsonToConnectionAsync(file.ConnectionId, ack);
                }
                else if (transport == "LAN")
                {
                    _ = _lan.BroadcastJsonAsync(ack);
                }
                else
                {
                    _ = _relay.SendJsonAsync(ack);
                }
            }
        }
    }

    public void HandleFileComplete(FileCompleteMessage complete, string transport, string? connectionId = null)
    {
        if (!IsValidTransferId(complete.TransferId)) return;
        if (!_inboundFiles.TryGetValue(complete.TransferId, out var file)) return;
        if (connectionId != null && !string.Equals(file.ConnectionId, connectionId, StringComparison.Ordinal)) return;
        if (!_inboundFiles.TryRemove(complete.TransferId, out file)) return;

        bool success = complete.Success;

        // Verify the declared byte/chunk counts and, when provided, the SHA-256 digest.
        if (file.ReceivedChunks != file.TotalChunks || file.ReceivedBytes != file.FileSize)
        {
            success = false;
        }

        if (success && file.Hasher != null && !string.IsNullOrEmpty(file.ExpectedSha256))
        {
            try
            {
                var actual = Convert.ToHexStringLower(file.Hasher.GetHashAndReset());
                if (!string.Equals(actual, file.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    success = false;
                }
            }
            catch
            {
                success = false;
            }
        }

        file.Dispose();

        if (success && File.Exists(file.PartFilePath))
        {
            try
            {
                // Atomic Rename: .part -> target file
                File.Move(file.PartFilePath, file.FinalFilePath, overwrite: true);
                _db.UpdateTransferStatus(complete.TransferId, "Completed", file.FinalFilePath);
                TransferCompleted?.Invoke(complete.TransferId, "Completed");

                var settings = _db.LoadSettings();
                if (settings.NotificationsEnabled)
                {
                    bool isImg = IsImageExtension(file.SafeFileName);
                    _toast.ShowFileToast(file.DeviceLabel, file.SafeFileName, file.FileSize, file.FinalFilePath, isImg, complete.TransferId);
                }
                return;
            }
            catch
            {
                success = false;
            }
        }

        // Failure: clean partial file
        if (File.Exists(file.PartFilePath))
        {
            try { File.Delete(file.PartFilePath); } catch { }
        }
        _db.UpdateTransferStatus(complete.TransferId, "Failed");
        TransferCompleted?.Invoke(complete.TransferId, "Failed");
    }

    private void FailInboundTransfer(ActiveInboundFile file, string reason)
    {
        if (!_inboundFiles.TryRemove(file.TransferId, out var removed)) return;

        try
        {
            removed.Dispose();
            if (File.Exists(removed.PartFilePath)) File.Delete(removed.PartFilePath);
        }
        catch { }

        _db.UpdateTransferStatus(removed.TransferId, "Failed");
        TransferCompleted?.Invoke(removed.TransferId, "Failed");
    }

    private void SweepStaleInboundTransfers()
    {
        try
        {
            var cutoff = DateTime.UtcNow - InboundIdleTimeout;
            foreach (var kvp in _inboundFiles)
            {
                if (kvp.Value.LastActivityUtc > cutoff) continue;
                FailInboundTransfer(kvp.Value, "Inbound transfer timed out");
            }
        }
        catch { }
    }

    private void HandleFileCancel(FileCancelMessage cancel)
    {
        if (!IsValidTransferId(cancel.TransferId)) return;

        if (_inboundFiles.TryRemove(cancel.TransferId, out var file))
        {
            file.Dispose();
            if (File.Exists(file.PartFilePath))
            {
                try { File.Delete(file.PartFilePath); } catch { }
            }
            _db.UpdateTransferStatus(cancel.TransferId, "Cancelled");
            TransferCompleted?.Invoke(cancel.TransferId, "Cancelled");
        }
    }

    private void HandleChunkAck(ChunkAckMessage ack)
    {
        if (!IsValidTransferId(ack.TransferId)) return;
        if (_pendingAckCallbacks.TryGetValue(ack.TransferId, out var callback))
        {
            callback(ack.AckedIndex);
        }
    }

    // --- Outbound Handlers (PC -> Phone) ---

    public async Task SendTextToPhoneAsync(string text, string transport = "Internet")
    {
        var transferId = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow.ToString("o");

        var msg = new TextSendMessage
        {
            TransferId = transferId,
            Text = text,
            Timestamp = now,
            SenderLabel = Environment.MachineName
        };

        if (transport == "LAN")
        {
            await _lan.BroadcastJsonAsync(msg);
        }
        else
        {
            await _relay.SendJsonAsync(msg);
        }

        var item = new TransferItem
        {
            TransferId = transferId,
            Direction = "Sent",
            Kind = "Text",
            DeviceLabel = "Phone",
            Transport = transport,
            TextContent = text,
            FilePath = null,
            Status = "Completed",
            CreatedAt = now
        };

        _db.AddTransfer(item);
        TransferAdded?.Invoke(item);
    }

    public async Task OfferFileToPhoneAsync(string filePath, string transport = "Internet")
    {
        if (!File.Exists(filePath)) return;

        var fi = new FileInfo(filePath);
        var transferId = Guid.NewGuid().ToString();
        _offeredFiles[transferId] = filePath;

        var offer = new PcOfferMessage
        {
            TransferId = transferId,
            Kind = "file",
            FileName = fi.Name,
            FileSize = fi.Length,
            MimeType = GetMimeType(fi.Extension),
            Timestamp = DateTime.UtcNow.ToString("o")
        };

        if (transport == "LAN")
        {
            await _lan.BroadcastJsonAsync(offer);
        }
        else
        {
            await _relay.SendJsonAsync(offer);
        }

        var item = new TransferItem
        {
            TransferId = transferId,
            Direction = "Sent",
            Kind = IsImageExtension(fi.Name) ? "Image" : "File",
            DeviceLabel = "Phone",
            Transport = transport,
            FileName = fi.Name,
            FilePath = filePath,
            FileSize = fi.Length,
            MimeType = offer.MimeType,
            Status = "InProgress",
            CreatedAt = DateTime.UtcNow.ToString("o")
        };

        _db.AddTransfer(item);
        TransferAdded?.Invoke(item);
    }

    /// <summary>
    /// When the phone calls pc_pull_file, stream binary chunks respecting sliding
    /// window backpressure, then send an explicit file_complete frame.
    /// </summary>
    public async Task HandlePullRequestAsync(string transferId, string? lanConnectionId = null)
    {
        if (!IsValidTransferId(transferId)) return;
        if (!_offeredFiles.TryGetValue(transferId, out var filePath) || !File.Exists(filePath)) return;

        var fi = new FileInfo(filePath);
        var totalChunks = (int)Math.Ceiling((double)fi.Length / ProtocolConstants.ChunkSize);

        try
        {
            if (totalChunks == 0)
            {
                await SendOutboundCompleteAsync(transferId, true, lanConnectionId);
                _db.UpdateTransferStatus(transferId, "Completed");
                TransferCompleted?.Invoke(transferId, "Completed");
                return;
            }

            int latestAck = -1;
            _pendingAckCallbacks[transferId] = (ack) => { latestAck = ack; };

            byte[] buffer = new byte[ProtocolConstants.ChunkSize];
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);

            for (uint chunkIdx = 0; chunkIdx < totalChunks; chunkIdx++)
            {
                // Backpressure: pause if more than 8 unacknowledged chunks in flight
                while (chunkIdx - latestAck > ProtocolConstants.MaxInFlightChunks)
                {
                    await Task.Delay(10);
                }

                int read = await fs.ReadAsync(buffer.AsMemory(0, ProtocolConstants.ChunkSize));
                if (read <= 0) break;

                if (lanConnectionId != null)
                {
                    await _lan.SendBinaryChunkToConnectionAsync(lanConnectionId, transferId, chunkIdx, buffer.AsMemory(0, read));
                }
                else
                {
                    await _relay.SendBinaryChunkAsync(transferId, chunkIdx, buffer.AsMemory(0, read));
                }

                var percent = (int)Math.Min(100, ((chunkIdx + 1) * 100) / totalChunks);
                TransferProgress?.Invoke(transferId, percent, (chunkIdx + 1) * ProtocolConstants.ChunkSize);
            }

            await SendOutboundCompleteAsync(transferId, true, lanConnectionId);
            _db.UpdateTransferStatus(transferId, "Completed");
            TransferCompleted?.Invoke(transferId, "Completed");
        }
        catch
        {
            await SendOutboundCompleteAsync(transferId, false, lanConnectionId);
            _db.UpdateTransferStatus(transferId, "Failed");
            TransferCompleted?.Invoke(transferId, "Failed");
        }
        finally
        {
            _pendingAckCallbacks.TryRemove(transferId, out _);
        }
    }

    private async Task SendOutboundCompleteAsync(string transferId, bool success, string? lanConnectionId)
    {
        var complete = new FileCompleteMessage
        {
            TransferId = transferId,
            Success = success,
            Error = success ? null : "Transfer failed"
        };

        if (lanConnectionId != null)
        {
            await _lan.SendJsonToConnectionAsync(lanConnectionId, complete);
        }
        else
        {
            await _relay.SendJsonAsync(complete);
        }
    }

    /// <summary>
    /// Explicit "Save as .txt" action from MainWindow UI.
    /// </summary>
    public async Task<string> SaveTextToFileAsync(string text, string? targetPath = null)
    {
        if (string.IsNullOrEmpty(targetPath))
        {
            var folder = GetEffectiveDownloadFolder();
            var fileName = $"note_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            targetPath = Path.Combine(folder, fileName);
        }
        await File.WriteAllTextAsync(targetPath, text);
        return targetPath;
    }

    public static bool IsImageExtension(string filename)
    {
        var ext = Path.GetExtension(filename).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".ico";
    }

    public static string GetMimeType(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".txt" => "text/plain",
            ".mp4" => "video/mp4",
            _ => "application/octet-stream"
        };
    }

    private static bool IsValidTransferId(string? id) =>
        !string.IsNullOrEmpty(id) && TransferIdRegex.IsMatch(id);

    private static bool IsValidInboundMeta(FileMetaMessage meta)
    {
        if (!IsValidTransferId(meta.TransferId)) return false;
        if (string.IsNullOrWhiteSpace(meta.FileName) || meta.FileName.Length > 255) return false;
        if (meta.FileSize < 0 || meta.FileSize > MaxFileSize) return false;
        if (meta.TotalChunks < 0 || meta.TotalChunks > 1_000_000) return false;
        if (meta.TotalChunks != (int)((meta.FileSize + ProtocolConstants.ChunkSize - 1) / ProtocolConstants.ChunkSize)) return false;
        if (meta.ChunkSize != 0 && meta.ChunkSize != ProtocolConstants.ChunkSize) return false;
        if ((meta.MimeType?.Length ?? 0) > 128) return false;
        if ((meta.SenderLabel?.Length ?? 0) > 80) return false;
        if (!string.IsNullOrEmpty(meta.Sha256) && !Sha256Regex.IsMatch(meta.Sha256)) return false;
        return true;
    }

    public void Dispose()
    {
        _inboundSweepTimer.Dispose();

        foreach (var file in _inboundFiles.Values)
        {
            file.Dispose();
        }
        _inboundFiles.Clear();
    }
}
