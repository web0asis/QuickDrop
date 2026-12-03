using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace QuickDrop.Desktop.Services;

public static class QrService
{
    /// <summary>
    /// Generates a crisp, frozen BitmapImage QR code from any payload string.
    /// Uses PngByteQRCode with quiet zone for fast scanning on mobile devices.
    /// </summary>
    public static BitmapImage GenerateQrBitmap(string payload, int pixelsPerModule = 10)
    {
        using var qrGenerator = new QRCodeGenerator();
        using var qrCodeData = qrGenerator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var qrCode = new PngByteQRCode(qrCodeData);
        var qrCodeBytes = qrCode.GetGraphic(pixelsPerModule);

        var image = new BitmapImage();
        using var ms = new MemoryStream(qrCodeBytes);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze(); // Crucial for low-RAM and cross-thread safety

        return image;
    }
}
