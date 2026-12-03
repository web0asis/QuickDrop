using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Tests;

public class SecurityTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly LocalDb _db;
    private readonly SecurityService _security;

    public SecurityTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), "QuickDrop_SecTest_" + Guid.NewGuid().ToString("N") + ".db");
        _db = new LocalDb(_tempDbPath);
        _security = new SecurityService(_db);
    }

    [Fact]
    public void HashToken_MatchesWorkerSha256Format_ByteForByte()
    {
        // Vector 1: Known string
        var input = "phone-secret-token";
        var hash = SecurityService.HashToken(input);

        // 64-character lowercase hex string
        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);

        // Standard SHA256 of "phone-secret-token"
        // cc213965363248ffd2090ee97c24ebd08add8078dc9fd933c65a23aefe4e6443
        Assert.Equal("cc213965363248ffd2090ee97c24ebd08add8078dc9fd933c65a23aefe4e6443", hash);
    }

    [Fact]
    public void DerivePcId_MatchesWorkerDerivation_32HexChars()
    {
        var secret = "test-host-secret-1234567890123456";
        var pcId = SecurityService.DerivePcId(secret);

        Assert.Equal(32, pcId.Length);
        Assert.Matches("^[0-9a-f]{32}$", pcId);

        var bytes = System.Text.Encoding.UTF8.GetBytes("quickdrop-pc-v1:" + secret);
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))[..32];
        Assert.Equal(expected, pcId);
    }

    [Fact]
    public void ValidatePairTicket_ExactMatch_ReturnsTrue()
    {
        var ticket = "secure-ticket-12345";
        Assert.True(_security.ValidatePairTicket(ticket, ticket));
        Assert.False(_security.ValidatePairTicket("wrong-ticket", ticket));
        Assert.False(_security.ValidatePairTicket("", ticket));
    }

    [Fact]
    public void RotateMasterKey_IncrementsVersion_AndRevokesAllDevices()
    {
        var settings = new AppSettings
        {
            PcId = "test-pc",
            PairTicket = "ticket-v1",
            PairingVersion = 1
        };
        _db.SaveSettings(settings);

        // Add 2 active paired devices
        _db.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = "dev-1", DeviceLabel = "Phone 1", TokenHash = "h1", IsRevoked = false });
        _db.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = "dev-2", DeviceLabel = "Phone 2", TokenHash = "h2", IsRevoked = false });

        var activeBefore = _db.GetPairedDevices(includeRevoked: false);
        Assert.Equal(2, activeBefore.Count);

        // Rotate Master Key
        var (newVersion, msg) = _security.RotateMasterKey(settings);

        Assert.Equal(2, newVersion);
        Assert.Equal(2, msg.NewPairingVersion);

        // Verify all paired devices are now revoked
        var activeAfter = _db.GetPairedDevices(includeRevoked: false);
        Assert.Empty(activeAfter);

        var allDevices = _db.GetPairedDevices(includeRevoked: true);
        Assert.Equal(2, allDevices.Count);
        Assert.All(allDevices, d => Assert.True(d.IsRevoked));
    }

    [Fact]
    public void ApprovePairRequest_EchoesRequestId_AndPersistsDevice()
    {
        var requestId = Guid.NewGuid().ToString();
        var approved = _security.ApprovePairRequest("Pixel 9", "My Laptop", "#0078D4", "Internet", requestId);

        Assert.Equal(requestId, approved.RequestId);
        Assert.Equal("My Laptop", approved.PcName);
        Assert.Equal("#0078D4", approved.AccentColor);
        Assert.NotEmpty(approved.DeviceId);
        Assert.NotEmpty(approved.DeviceToken);

        // Verify stored in DB
        var devices = _db.GetPairedDevices(includeRevoked: false);
        var found = devices.FirstOrDefault(d => d.DeviceId == approved.DeviceId);
        Assert.NotNull(found);
        Assert.Equal("Pixel 9", found.DeviceLabel);
        Assert.Equal("Internet", found.LastTransport);
    }

    [Fact]
    public void ProtocolMessages_JsonCasing_ExactParityWithWorker()
    {
        var req = new PairRequestMessage
        {
            PairTicket = "test-ticket",
            DeviceLabel = "iPhone 16",
            RequestId = "req-123"
        };

        var json = System.Text.Json.JsonSerializer.Serialize(req, RelayClient.JsonOptions);
        Assert.Contains("\"pairTicket\":", json);
        Assert.Contains("\"deviceLabel\":", json);
        Assert.Contains("\"requestId\":", json);
        Assert.Contains("\"type\":\"pair_request\"", json);

        var deserialized = System.Text.Json.JsonSerializer.Deserialize<PairRequestMessage>(json, RelayClient.JsonOptions);
        Assert.NotNull(deserialized);
        Assert.Equal("test-ticket", deserialized.PairTicket);
        Assert.Equal("iPhone 16", deserialized.DeviceLabel);
        Assert.Equal("req-123", deserialized.RequestId);
    }

    [Fact]
    public void PairRejectedMessage_SerializesProperlyWithCodeAndRequestId()
    {
        var rejected = new PairRejectedMessage
        {
            Reason = "Invalid pairing code",
            Code = "INVALID_TICKET",
            RequestId = "req-456"
        };

        var json = System.Text.Json.JsonSerializer.Serialize(rejected, RelayClient.JsonOptions);
        Assert.Contains("\"reason\":", json);
        Assert.Contains("\"code\":", json);
        Assert.Contains("\"requestId\":", json);
        Assert.Contains("\"type\":\"pair_rejected\"", json);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { File.Delete(_tempDbPath); } catch { }
    }
}
