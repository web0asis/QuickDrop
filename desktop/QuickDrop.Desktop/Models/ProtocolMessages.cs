using System.Text.Json.Serialization;

namespace QuickDrop.Desktop.Models;

public static class ProtocolConstants
{
    public const int ChunkSize = 512 * 1024; // 524,288 bytes (512 KB)
    public const int BinaryHeaderSize = 40;  // 36 bytes UUID + 4 bytes big-endian uint32
    public const int MaxInFlightChunks = 8;
    public const int AckInterval = 4;
}

public class BaseMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;
}

public class PairedDeviceSyncItem
{
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("tokenHash")]
    public string TokenHash { get; set; } = string.Empty;

    [JsonPropertyName("deviceLabel")]
    public string DeviceLabel { get; set; } = string.Empty;
}

public class HostHelloMessage : BaseMessage
{
    public HostHelloMessage() => Type = "host_hello";

    [JsonPropertyName("pcName")]
    public string PcName { get; set; } = string.Empty;

    [JsonPropertyName("accentColor")]
    public string AccentColor { get; set; } = string.Empty;

    [JsonPropertyName("pairingVersion")]
    public int PairingVersion { get; set; } = 1;

    [JsonPropertyName("pairTicketHash")]
    public string PairTicketHash { get; set; } = string.Empty;

    [JsonPropertyName("pairedDevices")]
    public List<PairedDeviceSyncItem> PairedDevices { get; set; } = [];
}

public class HostAckMessage : BaseMessage
{
    public HostAckMessage() => Type = "host_ack";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ready";

    [JsonPropertyName("pcName")]
    public string? PcName { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }
}

public class ClientAuthMessage : BaseMessage
{
    public ClientAuthMessage() => Type = "client_auth";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceToken")]
    public string DeviceToken { get; set; } = string.Empty;
}

public class ClientAuthOkMessage : BaseMessage
{
    public ClientAuthOkMessage() => Type = "client_auth_ok";
}

public class PairRequestMessage : BaseMessage
{
    public PairRequestMessage() => Type = "pair_request";

    [JsonPropertyName("pairTicket")]
    public string PairTicket { get; set; } = string.Empty;

    [JsonPropertyName("deviceLabel")]
    public string DeviceLabel { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }
}

public class PairApprovedMessage : BaseMessage
{
    public PairApprovedMessage() => Type = "pair_approved";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceToken")]
    public string DeviceToken { get; set; } = string.Empty;

    [JsonPropertyName("pcName")]
    public string PcName { get; set; } = string.Empty;

    [JsonPropertyName("accentColor")]
    public string AccentColor { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }
}

public class PairRejectedMessage : BaseMessage
{
    public PairRejectedMessage() => Type = "pair_rejected";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }
}

public class PairErrorMessage : BaseMessage
{
    public PairErrorMessage() => Type = "pair_error";

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }
}

public class TextSendMessage : BaseMessage
{
    public TextSendMessage() => Type = "text_send";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("senderLabel")]
    public string SenderLabel { get; set; } = string.Empty;
}

public class FileMetaMessage : BaseMessage
{
    public FileMetaMessage() => Type = "file_meta";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/octet-stream";

    [JsonPropertyName("totalChunks")]
    public int TotalChunks { get; set; }

    [JsonPropertyName("chunkSize")]
    public int ChunkSize { get; set; } = ProtocolConstants.ChunkSize;

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("senderLabel")]
    public string? SenderLabel { get; set; }
}

public class ChunkAckMessage : BaseMessage
{
    public ChunkAckMessage() => Type = "chunk_ack";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("ackedIndex")]
    public int AckedIndex { get; set; }

    [JsonPropertyName("windowSize")]
    public int WindowSize { get; set; } = 8;
}

public class FileCompleteMessage : BaseMessage
{
    public FileCompleteMessage() => Type = "file_complete";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("success")]
    public bool Success { get; set; } = true;

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public class FileCancelMessage : BaseMessage
{
    public FileCancelMessage() => Type = "file_cancel";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

public class PcOfferMessage : BaseMessage
{
    public PcOfferMessage() => Type = "pc_offer";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "file"; // "file" | "text"

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    [JsonPropertyName("fileSize")]
    public long? FileSize { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("textPreview")]
    public string? TextPreview { get; set; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;
}

public class PcPullFileMessage : BaseMessage
{
    public PcPullFileMessage() => Type = "pc_pull_file";

    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;
}

public class GuestCreateMessage : BaseMessage
{
    public GuestCreateMessage() => Type = "guest_create";

    [JsonPropertyName("guestToken")]
    public string GuestToken { get; set; } = string.Empty;

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = "single_download"; // "upload_only" | "single_download"

    [JsonPropertyName("expiresAt")]
    public long ExpiresAt { get; set; }

    [JsonPropertyName("maxDownloads")]
    public int? MaxDownloads { get; set; }

    [JsonPropertyName("transferMeta")]
    public object? TransferMeta { get; set; }
}

public class GuestRevokeMessage : BaseMessage
{
    public GuestRevokeMessage() => Type = "guest_revoke";

    [JsonPropertyName("guestToken")]
    public string GuestToken { get; set; } = string.Empty;
}

public class DeviceRevokeMessage : BaseMessage
{
    public DeviceRevokeMessage() => Type = "device_revoke";

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;
}

public class RotateMasterMessage : BaseMessage
{
    public RotateMasterMessage() => Type = "rotate_master";

    [JsonPropertyName("newPairingVersion")]
    public int NewPairingVersion { get; set; }
}
