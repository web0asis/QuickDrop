using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Desktop.Views;

public partial class MiniQrWindow : Window
{
    public enum QrMode { Net, Lan, Guest }

    private QrMode _currentMode = QrMode.Net;
    private string _activeUrl = string.Empty;
    private bool _isClosingExplicitly = false;

    public MiniQrWindow()
    {
        InitializeComponent();
        ApplySavedPositionAndSettings();
        WireEvents();
        RefreshQr();
        Loaded += (s, e) => { _ = Task.Delay(500).ContinueWith(_ => App.TrimWorkingSet()); };
        Closed += (s, e) => UnwireEvents();
    }

    private void WireEvents()
    {
        App.Relay.Connected += OnRelayConnected;
        App.Relay.Disconnected += OnRelayDisconnected;
    }

    private void UnwireEvents()
    {
        App.Relay.Connected -= OnRelayConnected;
        App.Relay.Disconnected -= OnRelayDisconnected;
    }

    private void OnRelayConnected()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x41)); // Green
            if (_currentMode == QrMode.Net) RefreshQr();
        });
    }

    private void OnRelayDisconnected(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xD8, 0x3B, 0x01)); // Red
            if (_currentMode == QrMode.Guest && string.IsNullOrEmpty(_activeUrl))
            {
                ModeHintText.Text = "Relay offline";
            }
        });
    }

    private void ApplySavedPositionAndSettings()
    {
        var settings = App.Database.LoadSettings();

        // 1. Topmost & Opacity
        Topmost = settings.MiniQrTopmost;
        MenuTopmost.IsChecked = Topmost;
        Opacity = Math.Clamp(settings.MiniQrOpacity, 0.4, 1.0);

        // 2. PC Name
        PcNameText.Text = string.IsNullOrWhiteSpace(settings.PcName) ? Environment.MachineName : settings.PcName;

        // 3. Restore and Clamp Window Position
        double targetX = settings.MiniQrX ?? (SystemParameters.WorkArea.Right - Width - 30);
        double targetY = settings.MiniQrY ?? (SystemParameters.WorkArea.Bottom - Height - 50);

        // Clamp against all active monitors
        double minX = SystemParameters.VirtualScreenLeft;
        double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width;
        double minY = SystemParameters.VirtualScreenTop;
        double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height;

        Left = Math.Clamp(targetX, minX, Math.Max(minX, maxX));
        Top = Math.Clamp(targetY, minY, Math.Max(minY, maxY));
    }

    public void RefreshState()
    {
        var settings = App.Database.LoadSettings();
        PcNameText.Text = string.IsNullOrWhiteSpace(settings.PcName) ? Environment.MachineName : settings.PcName;
        RefreshQr();
    }

    public void RefreshQr()
    {
        var settings = App.Database.LoadSettings();
        _activeUrl = string.Empty;

        switch (_currentMode)
        {
            case QrMode.Net:
                ModePillText.Text = "NET";
                ModePill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(settings.AccentColor ?? "#0078D4"));
                ModeHintText.Text = "Internet pairing";
                _activeUrl = $"{settings.WorkerBaseUrl.TrimEnd('/')}/?pair=1&pc={settings.PcId}&key={Uri.EscapeDataString(settings.PairTicket)}&name={Uri.EscapeDataString(settings.PcName)}&v={settings.PairingVersion}&color={Uri.EscapeDataString(settings.AccentColor ?? "#0078D4")}";
                break;

            case QrMode.Lan:
                ModePillText.Text = "LAN";
                ModePill.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x41));
                ModeHintText.Text = "Local Wi-Fi link";
                var lanIp = App.Lan.LocalIpAddress ?? LanServer.DetectPrimaryLanIp();
                _activeUrl = $"http://{lanIp}:{settings.LanPort}/?pair=1&pc={settings.PcId}&key={Uri.EscapeDataString(settings.PairTicket)}&name={Uri.EscapeDataString(settings.PcName)}&v={settings.PairingVersion}&color={Uri.EscapeDataString(settings.AccentColor ?? "#0078D4")}&mode=lan";
                break;

            case QrMode.Guest:
                ModePillText.Text = "GUEST";
                ModePill.Background = new SolidColorBrush(Color.FromRgb(0x5C, 0x2D, 0x91));
                ModeHintText.Text = "15m Receive QR";
                // Get or create guest upload link
                var activeLinks = App.GuestLinks.GetActiveLinks().Where(l => l.Scope == "upload_only").ToList();
                if (activeLinks.Count > 0)
                {
                    _activeUrl = activeLinks[0].Url;
                }
                else
                {
                    QrImage.Source = null;
                    if (!App.Relay.IsConnected)
                    {
                        ModeHintText.Text = "Relay offline";
                        return;
                    }

                    ModeHintText.Text = "Creating guest link...";
                    _ = CreateGuestLinkAsync();
                    return;
                }
                break;
        }

        if (!string.IsNullOrEmpty(_activeUrl))
        {
            QrImage.Source = QrService.GenerateQrBitmap(_activeUrl, 8);
        }
        else
        {
            QrImage.Source = null;
        }
    }

    private async Task CreateGuestLinkAsync()
    {
        try
        {
            var created = await App.GuestLinks.CreateUploadLinkAsync(15);
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (Dispatcher.HasShutdownStarted || _currentMode != QrMode.Guest) return;
                _activeUrl = created.Url;
                ModeHintText.Text = "15m Receive QR";
                QrImage.Source = QrService.GenerateQrBitmap(_activeUrl, 8);
            });
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (Dispatcher.HasShutdownStarted || _currentMode != QrMode.Guest) return;
                _activeUrl = string.Empty;
                QrImage.Source = null;
                ModeHintText.Text = ex is InvalidOperationException ? "Relay offline" : "Guest link failed";
            });
        }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            // Do not drag if user clicked a button or interactive child
            if (FindVisualParent<Button>(dep) != null) return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            SavePosition();
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        OpenMainWindow();
    }

    private void SavePosition()
    {
        var settings = App.Database.LoadSettings();
        settings.MiniQrX = Left;
        settings.MiniQrY = Top;
        App.Database.SaveSettings(settings);
    }

    private void BtnExpand_Click(object sender, RoutedEventArgs e) => OpenMainWindow();

    private void BtnHide_Click(object sender, RoutedEventArgs e) => Hide();

    private void ModePill_Click(object sender, RoutedEventArgs e)
    {
        _currentMode = _currentMode switch
        {
            QrMode.Net => QrMode.Lan,
            QrMode.Lan => QrMode.Guest,
            _ => QrMode.Net
        };
        RefreshQr();
    }

    private void MenuExpand_Click(object sender, RoutedEventArgs e) => OpenMainWindow();

    private void MenuTopmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = MenuTopmost.IsChecked;
        var settings = App.Database.LoadSettings();
        settings.MiniQrTopmost = Topmost;
        App.Database.SaveSettings(settings);
    }

    private void MenuModeNet_Click(object sender, RoutedEventArgs e)
    {
        _currentMode = QrMode.Net;
        RefreshQr();
    }

    private void MenuModeLan_Click(object sender, RoutedEventArgs e)
    {
        _currentMode = QrMode.Lan;
        RefreshQr();
    }

    private void MenuModeGuest_Click(object sender, RoutedEventArgs e)
    {
        _currentMode = QrMode.Guest;
        RefreshQr();
    }

    private void MenuCopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_activeUrl))
        {
            try
            {
                System.Windows.Clipboard.SetText(_activeUrl);
            }
            catch { }
        }
    }

    private void MenuOpacity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && double.TryParse(mi.Tag?.ToString(), out var op))
        {
            Opacity = op;
            var settings = App.Database.LoadSettings();
            settings.MiniQrOpacity = op;
            App.Database.SaveSettings(settings);
        }
    }

    private void MenuHide_Click(object sender, RoutedEventArgs e) => Hide();

    private void OpenMainWindow()
    {
        App.ShowMainWindow();
    }

    public void CloseExplicitly()
    {
        _isClosingExplicitly = true;
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isClosingExplicitly)
        {
            e.Cancel = true;
            Hide();
            SavePosition();
        }
    }

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        var parentObj = VisualTreeHelper.GetParent(child);
        if (parentObj == null) return null;
        if (parentObj is T parent) return parent;
        return FindVisualParent<T>(parentObj);
    }
}
