namespace QuickDrop.Desktop.Models;

public class PairedDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceLabel { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string LastTransport { get; set; } = "Internet"; // "Internet" | "LAN"
    public string FirstPairedAt { get; set; } = DateTime.UtcNow.ToString("o");
    public string LastSeenAt { get; set; } = DateTime.UtcNow.ToString("o");
    public bool IsRevoked { get; set; }
}
