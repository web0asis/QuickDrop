using System.Security.Cryptography;
using System.Text;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Services;

public class SecurityService
{
    private readonly LocalDb _db;

    public SecurityService(LocalDb db)
    {
        _db = db;
    }

    /// <summary>
    /// Computes lowercase SHA-256 hex string matching worker/src/pc-room.ts hashToken() byte-for-byte.
    /// </summary>
    public static string HashToken(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(token);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Derives pcId deterministically from hostSecret: lowercase hex of first 32 chars of SHA-256("quickdrop-pc-v1:" + hostSecret).
    /// </summary>
    public static string DerivePcId(string hostSecret)
    {
        var bytes = Encoding.UTF8.GetBytes("quickdrop-pc-v1:" + hostSecret);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash)[..32];
    }

    /// <summary>
    /// Generates a cryptographically random URL-safe string with an exact requested length.
    /// Hex avoids Base64 padding/slicing edge cases and is safe in URLs and SQLite keys.
    /// </summary>
    public static string GenerateUrlSafeId(int length = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var bytes = RandomNumberGenerator.GetBytes((length + 1) / 2);
        return Convert.ToHexStringLower(bytes)[..length];
    }

    /// <summary>
    /// Ensures PC identity (pcId, pcName, hostSecret, pairTicket) is initialized in SQLite.
    /// PcId is always derived deterministically from HostSecret.
    /// </summary>
    public AppSettings EnsureIdentityInitialized(AppSettings settings)
    {
        bool changed = false;

        if (string.IsNullOrEmpty(settings.HostSecret))
        {
            settings.HostSecret = GenerateUrlSafeId(32);
            changed = true;
        }

        var derivedPcId = DerivePcId(settings.HostSecret);
        if (settings.PcId != derivedPcId)
        {
            settings.PcId = derivedPcId;
            changed = true;
        }

        if (string.IsNullOrEmpty(settings.PcName))
        {
            settings.PcName = Environment.MachineName;
            changed = true;
        }

        if (string.IsNullOrEmpty(settings.PairTicket))
        {
            settings.PairTicket = GenerateUrlSafeId(16);
            changed = true;
        }

        if (changed)
        {
            _db.SaveSettings(settings);
        }

        return settings;
    }

    /// <summary>
    /// Rotates the active pairing ticket and saves to SQLite.
    /// </summary>
    public string RotatePairTicket(AppSettings settings)
    {
        settings.PairTicket = GenerateUrlSafeId(16);
        _db.SaveSettings(settings);
        return settings.PairTicket;
    }

    /// <summary>
    /// Approves a pair_request from a client: generates unique per-device credentials and stores in SQLite.
    /// </summary>
    public PairApprovedMessage ApprovePairRequest(string deviceLabel, string pcName, string accentColor, string transport = "Internet", string? requestId = null)
    {
        var deviceId = Guid.NewGuid().ToString();
        var deviceToken = GenerateUrlSafeId(32);
        var tokenHash = HashToken(deviceToken);

        var device = new PairedDevice
        {
            DeviceId = deviceId,
            DeviceLabel = string.IsNullOrWhiteSpace(deviceLabel) ? "Mobile Device" : deviceLabel,
            TokenHash = tokenHash,
            LastTransport = transport,
            FirstPairedAt = DateTime.UtcNow.ToString("o"),
            LastSeenAt = DateTime.UtcNow.ToString("o"),
            IsRevoked = false
        };

        _db.AddOrUpdatePairedDevice(device);

        return new PairApprovedMessage
        {
            DeviceId = deviceId,
            DeviceToken = deviceToken,
            PcName = pcName,
            AccentColor = accentColor,
            RequestId = requestId
        };
    }

    /// <summary>
    /// Validates an incoming pairTicket against the active ticket.
    /// </summary>
    public bool ValidatePairTicket(string incomingTicket, string activeTicket)
    {
        if (string.IsNullOrEmpty(incomingTicket) || string.IsNullOrEmpty(activeTicket))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(incomingTicket),
            Encoding.UTF8.GetBytes(activeTicket));
    }

    /// <summary>
    /// Rotates the Master Key: increments pairingVersion, revokes all paired devices.
    /// </summary>
    public (int newVersion, RotateMasterMessage message) RotateMasterKey(AppSettings settings)
    {
        settings.PairingVersion++;
        settings.PairTicket = GenerateUrlSafeId(16);
        _db.SaveSettings(settings);
        _db.RevokeAllDevices();

        return (settings.PairingVersion, new RotateMasterMessage
        {
            NewPairingVersion = settings.PairingVersion
        });
    }

    /// <summary>
    /// Creates a guest token with embedded pcId: "<pcId>.<secret>".
    /// </summary>
    public string CreateGuestToken(string pcId)
    {
        var secret = GenerateUrlSafeId(24);
        return $"{pcId}.{secret}";
    }
}
