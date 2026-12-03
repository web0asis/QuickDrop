namespace QuickDrop.Desktop.Models;

public class AppSettings
{
    public string PcId { get; set; } = string.Empty;
    public string PcName { get; set; } = Environment.MachineName;
    public string AccentColor { get; set; } = "#0078D4";
    public string HostSecret { get; set; } = string.Empty;
    public string PairTicket { get; set; } = string.Empty;
    public int PairingVersion { get; set; } = 1;
    public string WorkerBaseUrl { get; set; } = "http://127.0.0.1:8787";
    public string DownloadFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "QuickDrop");
    public bool SortByDate { get; set; } = true;
    public string ThemeMode { get; set; } = "System"; // "System" | "Light" | "Dark"
    public string MinimizeMode { get; set; } = "Tray";  // "MiniQr" | "Tray"
    public bool StartWithWindows { get; set; } = false;
    public string StartMode { get; set; } = "Tray";     // "Tray" | "MiniQr"
    public bool NotificationsEnabled { get; set; } = true;
    public bool AutoCopyText { get; set; } = false;
    public bool LanEnabled { get; set; } = false;
    public int LanPort { get; set; } = 48290;
    public bool MiniQrTopmost { get; set; } = true;
    public double MiniQrOpacity { get; set; } = 1.0;
    public double? MiniQrX { get; set; }
    public double? MiniQrY { get; set; }
    public bool PauseReceiving { get; set; } = false;
    public bool DailySubfolders { get; set; } = false;
}
