using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace QuickDrop.Desktop.Models;

public class TransferItem : INotifyPropertyChanged
{
    private string _status = "Completed";
    private string? _filePath;
    private long? _fileSize;
    private int _progressPercent = 0;
    private long _bytesTransferred = 0;

    public string TransferId { get; set; } = string.Empty;
    public string Direction { get; set; } = "Received"; // "Received" | "Sent"
    public string Kind { get; set; } = "File";           // "Text" | "Image" | "File"
    public string? DeviceId { get; set; }
    public string DeviceLabel { get; set; } = "Phone";
    public string Transport { get; set; } = "Internet";   // "Internet" | "LAN"
    public string? TextContent { get; set; }             // Kept in memory/DB; NEVER auto-saved as a file
    public string? FileName { get; set; }

    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath != value)
            {
                _filePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FileExistsOnDisk));
            }
        }
    }

    public long? FileSize
    {
        get => _fileSize;
        set
        {
            if (_fileSize != value)
            {
                _fileSize = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FormattedSize));
            }
        }
    }

    public string? MimeType { get; set; }

    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsInProgress));
            }
        }
    }

    public int ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (_progressPercent != value)
            {
                _progressPercent = value;
                OnPropertyChanged();
            }
        }
    }

    public long BytesTransferred
    {
        get => _bytesTransferred;
        set
        {
            if (_bytesTransferred != value)
            {
                _bytesTransferred = value;
                OnPropertyChanged();
            }
        }
    }

    public string CreatedAt { get; set; } = DateTime.UtcNow.ToString("o");

    // UI Computed Properties
    public bool IsText => Kind == "Text";
    public bool IsImage => Kind == "Image";
    public bool IsFile => Kind == "File";
    public bool IsReceived => Direction == "Received";
    public bool IsInProgress => Status == "InProgress";

    public string FormattedSize
    {
        get
        {
            if (!FileSize.HasValue || FileSize.Value == 0) return string.Empty;
            string[] sizes = ["B", "KB", "MB", "GB"];
            double len = FileSize.Value;
            int order = 0;
            while (len >= 1024 && order < sizes.Length - 1)
            {
                order++;
                len /= 1024;
            }
            return $"{len:0.#} {sizes[order]}";
        }
    }

    public string DisplayTitle => IsText
        ? (string.IsNullOrWhiteSpace(TextContent)
            ? "Text"
            : (TextContent.Trim().Length > 260 ? TextContent.Trim()[..260] + "..." : TextContent.Trim()))
        : (FileName ?? "File");

    public string SubtitleMeta => string.IsNullOrEmpty(FormattedSize)
        ? $"{DeviceLabel} \u2022 {FormattedTime}"
        : $"{DeviceLabel} \u2022 {FormattedTime} \u2022 {FormattedSize}";

    public bool FileExistsOnDisk => !string.IsNullOrEmpty(FilePath) && System.IO.File.Exists(FilePath);

    public string FormattedTime
    {
        get
        {
            if (DateTime.TryParse(CreatedAt, out var dt))
            {
                var local = dt.ToLocalTime();
                return local.Date == DateTime.Today
                    ? local.ToString("HH:mm")
                    : local.ToString("MMM dd, HH:mm");
            }
            return CreatedAt;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
