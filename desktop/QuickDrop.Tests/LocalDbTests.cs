using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Tests;

public class LocalDbTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly string _tempFolder;
    private readonly LocalDb _db;

    public LocalDbTests()
    {
        _tempFolder = Path.Combine(Path.GetTempPath(), "QuickDrop_DbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempFolder);
        _tempDbPath = Path.Combine(_tempFolder, "quickdrop_test.db");
        _db = new LocalDb(_tempDbPath);
    }

    [Fact]
    public void Settings_SaveAndLoad_PreservesAllProperties()
    {
        var settings = new AppSettings
        {
            PcId = SecurityService.DerivePcId("super-secret-host-key"),
            PcName = "Ultimate Battlestation",
            AccentColor = "#FF5722",
            HostSecret = "super-secret-host-key",
            PairTicket = "ticket-999",
            PairingVersion = 3,
            WorkerBaseUrl = "https://quickdrop.myworker.dev",
            DownloadFolder = @"C:\Transfers\QuickDrop",
            ThemeMode = "Dark",
            MinimizeMode = "MiniQr",
            StartWithWindows = true,
            NotificationsEnabled = false,
            AutoCopyText = true,
            LanEnabled = true,
            LanPort = 50000,
            PauseReceiving = true,
            DailySubfolders = true,
            MiniQrTopmost = false,
            MiniQrOpacity = 0.85
        };

        _db.SaveSettings(settings);
        var loaded = _db.LoadSettings();

        Assert.Equal(SecurityService.DerivePcId("super-secret-host-key"), loaded.PcId);
        Assert.Equal("Ultimate Battlestation", loaded.PcName);
        Assert.Equal("#FF5722", loaded.AccentColor);
        Assert.Equal("super-secret-host-key", loaded.HostSecret);
        Assert.Equal("ticket-999", loaded.PairTicket);
        Assert.Equal(3, loaded.PairingVersion);
        Assert.Equal("https://quickdrop.myworker.dev", loaded.WorkerBaseUrl);
        Assert.Equal(@"C:\Transfers\QuickDrop", loaded.DownloadFolder);
        Assert.Equal("Dark", loaded.ThemeMode);
        Assert.Equal("MiniQr", loaded.MinimizeMode);
        Assert.True(loaded.StartWithWindows);
        Assert.False(loaded.NotificationsEnabled);
        Assert.True(loaded.AutoCopyText);
        Assert.True(loaded.LanEnabled);
        Assert.Equal(50000, loaded.LanPort);
        Assert.True(loaded.PauseReceiving);
        Assert.True(loaded.DailySubfolders);
        Assert.False(loaded.MiniQrTopmost);
        Assert.Equal(0.85, loaded.MiniQrOpacity, precision: 2);
    }

    [Fact]
    public void Transfers_IncomingText_StrictlyStoredWithNullFilePath()
    {
        var textItem = new TransferItem
        {
            TransferId = Guid.NewGuid().ToString(),
            Direction = "Received",
            Kind = "Text",
            DeviceLabel = "Android Chrome",
            Transport = "Internet",
            TextContent = "Meeting note: discuss API design at 3 PM",
            FilePath = null, // Memory-only by default!
            Status = "Completed"
        };

        _db.AddTransfer(textItem);

        var list = _db.GetTransfers();
        Assert.Single(list);

        var loaded = list[0];
        Assert.Equal(textItem.TransferId, loaded.TransferId);
        Assert.Equal("Meeting note: discuss API design at 3 PM", loaded.TextContent);
        Assert.Null(loaded.FilePath);
        Assert.True(loaded.IsText);
    }

    [Fact]
    public void Transfers_ClearAll_SupportsOptionalDiskFileDeletion()
    {
        var fileOnDisk = Path.Combine(_tempFolder, "sample_received.pdf");
        File.WriteAllText(fileOnDisk, "PDF CONTENT");

        var item = new TransferItem
        {
            TransferId = "tx-1",
            Direction = "Received",
            Kind = "File",
            DeviceLabel = "Pixel 9",
            Transport = "Internet",
            FileName = "sample_received.pdf",
            FilePath = fileOnDisk,
            FileSize = 11,
            Status = "Completed"
        };

        _db.AddTransfer(item);
        Assert.True(File.Exists(fileOnDisk));

        // Configure DownloadFolder to temp test folder so path-traversal safety check recognizes it
        _db.SetSetting("download_folder", _tempFolder);

        // Clear All with deleteFilesFromDisk = true
        _db.ClearTransfers(deleteFilesFromDisk: true);

        Assert.Empty(_db.GetTransfers());
        Assert.False(File.Exists(fileOnDisk), "File should be deleted from disk when deleteFilesFromDisk is true");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_tempFolder, true); } catch { }
    }
}
