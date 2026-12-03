using System.Diagnostics;
using Microsoft.Toolkit.Uwp.Notifications;
using QuickDrop.Desktop.Data;

namespace QuickDrop.Desktop.Services;

public class ToastService
{
    private readonly LocalDb _db;

    public event Action<string>? OpenTransferRequested; // transferId

    public ToastService(LocalDb db)
    {
        _db = db;
        try
        {
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
        }
        catch { }
    }

    public void ShowTextToast(string sender, string text, string transferId)
    {
        var settings = _db.LoadSettings();
        if (!settings.NotificationsEnabled) return;

        try
        {
            var truncated = text.Length > 100 ? text[..100] + "..." : text;

            new ToastContentBuilder()
                .AddText($"💬 Text from {sender}")
                .AddText(truncated)
                .AddArgument("action", "view")
                .AddArgument("transferId", transferId)
                .AddButton(new ToastButton()
                    .SetContent("Copy")
                    .AddArgument("action", "copy")
                    .AddArgument("transferId", transferId)
                    .SetBackgroundActivation())
                .Show();
        }
        catch { }
    }

    public void ShowFileToast(string sender, string fileName, long fileSize, string filePath, bool isImage, string transferId)
    {
        var settings = _db.LoadSettings();
        if (!settings.NotificationsEnabled) return;

        try
        {
            string sizeStr = FormatBytes(fileSize);
            var builder = new ToastContentBuilder()
                .AddText($"📥 Received {fileName} ({sizeStr})")
                .AddText($"From {sender}")
                .AddArgument("action", "view")
                .AddArgument("transferId", transferId)
                .AddButton(new ToastButton()
                    .SetContent("Open Folder")
                    .AddArgument("action", "openFolder")
                    .AddArgument("path", filePath)
                    .SetBackgroundActivation());

            if (isImage && File.Exists(filePath))
            {
                builder.AddHeroImage(new Uri(filePath));
            }

            builder.Show();
        }
        catch { }
    }

    public void ShowInfoToast(string title, string message)
    {
        var settings = _db.LoadSettings();
        if (!settings.NotificationsEnabled) return;

        try
        {
            new ToastContentBuilder()
                .AddText(title)
                .AddText(message)
                .Show();
        }
        catch { }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        var args = ToastArguments.Parse(e.Argument);

        if (args.TryGetValue("action", out var action))
        {
            if (action == "copy" && args.TryGetValue("transferId", out var tid))
            {
                var transfers = _db.GetTransfers(50);
                var item = transfers.FirstOrDefault(t => t.TransferId == tid);
                if (item?.TextContent != null)
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        System.Windows.Clipboard.SetText(item.TextContent);
                    });
                }
            }
            else if (action == "openFolder" && args.TryGetValue("path", out var path))
            {
                if (File.Exists(path))
                {
                    Process.Start("explorer.exe", $"/select,\"{path}\"");
                }
            }
            else if (action == "view" && args.TryGetValue("transferId", out var viewTid))
            {
                OpenTransferRequested?.Invoke(viewTid);
            }
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = ["B", "KB", "MB", "GB"];
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.#} {sizes[order]}";
    }
}
