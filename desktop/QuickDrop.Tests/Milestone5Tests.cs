using System.IO;
using System.Net;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;
using Xunit;

namespace QuickDrop.Tests;

public class Milestone5Tests
{
    [Fact]
    public void LanServer_DetectPrimaryLanIp_ReturnsValidNonEmptyIpv4()
    {
        var ip = LanServer.DetectPrimaryLanIp();
        Assert.False(string.IsNullOrWhiteSpace(ip));
        Assert.True(IPAddress.TryParse(ip, out var parsed));
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, parsed.AddressFamily);
        Assert.False(ip.StartsWith("169.254."), "Must not return APIPA 169.254.x.x");
    }

    [Fact]
    public void TransferItem_PropertyChangesAndFormatting_WorkAsExpected()
    {
        var item = new TransferItem
        {
            TransferId = Guid.NewGuid().ToString(),
            Kind = "Text",
            TextContent = "Hello World!",
            Direction = "Received"
        };

        // DisplayTitle for short text
        Assert.Equal("Hello World!", item.DisplayTitle);
        Assert.True(item.IsText);
        Assert.True(item.IsReceived);
        Assert.False(item.IsFile);

        // Truncated DisplayTitle for long text
        item.TextContent = new string('A', 300);
        Assert.Equal(263, item.DisplayTitle.Length); // 260 chars + "..."

        // FormattedSize
        item.FileSize = 1024;
        Assert.Equal("1 KB", item.FormattedSize);
        item.FileSize = 1024 * 1024 * 5;
        Assert.Equal("5 MB", item.FormattedSize);

        // INotifyPropertyChanged event tracking
        var changedProps = new List<string>();
        item.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != null) changedProps.Add(e.PropertyName);
        };

        item.Status = "InProgress";
        Assert.Contains("Status", changedProps);
        Assert.Contains("IsInProgress", changedProps);
        Assert.True(item.IsInProgress);

        item.ProgressPercent = 50;
        Assert.Contains("ProgressPercent", changedProps);

        item.BytesTransferred = 512 * 1024;
        Assert.Contains("BytesTransferred", changedProps);

        // File existence
        var tempFile = Path.GetTempFileName();
        try
        {
            item.FilePath = tempFile;
            Assert.Contains("FilePath", changedProps);
            Assert.Contains("FileExistsOnDisk", changedProps);
            Assert.True(item.FileExistsOnDisk);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        Assert.False(item.FileExistsOnDisk);
    }

    [Fact]
    public void ShellIconHelper_GracefullyHandlesNullOrMissingPaths()
    {
        var iconNull = ShellIconHelper.GetFileIcon(null);
        Assert.Null(iconNull);

        var iconMissing = ShellIconHelper.GetFileIcon(@"C:\non_existent_folder_xyz\missing_file.xyz");
        Assert.Null(iconMissing);
    }

    [Fact]
    public void SecurityService_CreateGuestToken_HasCorrectFormat()
    {
        using var db = new LocalDb(Path.Combine(Path.GetTempPath(), $"test_sec_{Guid.NewGuid()}.db"));
        var sec = new SecurityService(db);

        var token = sec.CreateGuestToken("pc-12345");
        Assert.StartsWith("pc-12345.", token);
        var parts = token.Split('.');
        Assert.Equal(2, parts.Length);
        Assert.Equal("pc-12345", parts[0]);
        Assert.True(parts[1].Length >= 20);
    }

    private sealed class FakeGuestRelay : IGuestRelay
    {
        public bool IsConnected { get; set; } = true;
        public List<object> Sent { get; } = [];
        public event Action? Connected;

        public Task SendJsonAsync<T>(T message, CancellationToken ct = default) where T : class
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public void RaiseConnected() => Connected?.Invoke();
    }

    [Fact]
    public async Task GuestLinkService_OfflineRelay_ThrowsClearError()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"test_guest_offline_{Guid.NewGuid()}.db");
        using var db = new LocalDb(dbPath);
        var sec = new SecurityService(db);
        var settings = db.LoadSettings();
        settings = sec.EnsureIdentityInitialized(settings);
        db.SaveSettings(settings);

        using var relay = new RelayClient(db);
        await using var lan = new LanServer(db, sec);
        var toast = new ToastService(db);
        using var transfers = new TransferManager(db, relay, lan, toast);

        var offlineRelay = new FakeGuestRelay { IsConnected = false };
        using var guestLinks = new GuestLinkService(db, sec, offlineRelay, transfers);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => guestLinks.CreateUploadLinkAsync(15));
        Assert.Contains("offline", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(guestLinks.GetActiveLinks());
        Assert.Empty(offlineRelay.Sent);
    }

    [Fact]
    public async Task GuestLinkService_CreateUploadAndDownloadLinks_GeneratesExpectedLinks()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"test_guest_{Guid.NewGuid()}.db");
        using var db = new LocalDb(dbPath);
        var sec = new SecurityService(db);
        var settings = db.LoadSettings();
        settings = sec.EnsureIdentityInitialized(settings);
        settings.WorkerBaseUrl = "https://quickdrop.test.workers.dev";
        db.SaveSettings(settings);

        using var relay = new RelayClient(db);
        await using var lan = new LanServer(db, sec);
        var toast = new ToastService(db);
        using var transfers = new TransferManager(db, relay, lan, toast);

        var fakeRelay = new FakeGuestRelay { IsConnected = true };
        using var guestLinks = new GuestLinkService(db, sec, fakeRelay, transfers);

        // 1. Create Upload Link
        var uploadLink = await guestLinks.CreateUploadLinkAsync(15);
        Assert.NotNull(uploadLink);
        Assert.Equal("upload_only", uploadLink.Scope);
        Assert.Equal("15m Upload", uploadLink.ScopeDisplay);
        Assert.StartsWith("https://quickdrop.test.workers.dev/g/", uploadLink.Url);
        Assert.False(string.IsNullOrEmpty(uploadLink.Countdown));
        Assert.Single(fakeRelay.Sent);
        Assert.IsType<GuestCreateMessage>(fakeRelay.Sent[0]);

        // 2. Create Download Link for temporary test file
        var tempFile = Path.Combine(Path.GetTempPath(), $"sample_{Guid.NewGuid()}.txt");
        await File.WriteAllTextAsync(tempFile, "Sample content for guest download test");

        try
        {
            var downloadLink = await guestLinks.CreateDownloadLinkAsync(tempFile, 15);
            Assert.NotNull(downloadLink);
            Assert.Equal("single_download", downloadLink.Scope);
            Assert.Equal("1-Time Download", downloadLink.ScopeDisplay);
            Assert.Equal(Path.GetFileName(tempFile), downloadLink.FileName);
            Assert.StartsWith("https://quickdrop.test.workers.dev/g/", downloadLink.Url);
            Assert.Equal(2, fakeRelay.Sent.Count);

            // Active links list
            var active = guestLinks.GetActiveLinks();
            Assert.Equal(2, active.Count);

            // Revoke upload link
            await guestLinks.RevokeLinkAsync(uploadLink.Token);
            var afterRevoke = guestLinks.GetActiveLinks();
            Assert.Single(afterRevoke);
            Assert.Equal(downloadLink.Token, afterRevoke[0].Token);
            Assert.IsType<GuestRevokeMessage>(fakeRelay.Sent[^1]);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AppIcon_PackResourceUri_LoadsSuccessfullyFromAssembly()
    {
        if (!UriParser.IsKnownScheme("pack"))
        {
            _ = new System.Windows.Application();
        }

        var uri = new Uri("pack://application:,,,/QuickDrop;component/Assets/AppIcon.ico", UriKind.Absolute);
        var streamInfo = System.Windows.Application.GetResourceStream(uri);
        Assert.NotNull(streamInfo);
        Assert.True(streamInfo.Stream.Length > 0);

        using var icon = new System.Drawing.Icon(streamInfo.Stream);
        Assert.NotNull(icon);
        Assert.True(icon.Width > 0);
    }
}
