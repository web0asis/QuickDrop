using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Desktop.Views;

public partial class SettingsWindow : Window
{
    private AppSettings _settings;

    public SettingsWindow()
    {
        InitializeComponent();
        _settings = App.Database.LoadSettings();
        LoadCurrentSettings();
        WireGuestEvents();
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageGeneral == null) return;

        PageGeneral.Visibility = NavGeneral?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageTransfers.Visibility = NavTransfers?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLan.Visibility = NavLan?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDevices.Visibility = NavDevices?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGuests.Visibility = NavGuests?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = NavSystem?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WireGuestEvents()
    {
        App.GuestLinks.LinksChanged += OnGuestLinksChanged;
        Closed += (s, e) => App.GuestLinks.LinksChanged -= OnGuestLinksChanged;
    }

    private void OnGuestLinksChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            ListGuestLinks.ItemsSource = App.GuestLinks.GetActiveLinks();
        });
    }

    private void LoadCurrentSettings()
    {
        TxtPcName.Text = string.IsNullOrWhiteSpace(_settings.PcName) ? Environment.MachineName : _settings.PcName;

        // Accent Color
        switch (_settings.AccentColor?.ToUpperInvariant())
        {
            case "#107C41": ColorGreen.IsChecked = true; break;
            case "#5C2D91": ColorPurple.IsChecked = true; break;
            case "#D83B01": ColorOrange.IsChecked = true; break;
            case "#008272": ColorTeal.IsChecked = true; break;
            default: ColorBlue.IsChecked = true; break;
        }

        TxtWorkerUrl.Text = _settings.WorkerBaseUrl;
        TxtDownloadFolder.Text = _settings.DownloadFolder;
        ChkDailySubfolders.IsChecked = _settings.DailySubfolders;
        ChkNotifications.IsChecked = _settings.NotificationsEnabled;
        ChkAutoCopyText.IsChecked = _settings.AutoCopyText;

        ChkLanEnabled.IsChecked = _settings.LanEnabled;
        TxtLanPort.Text = _settings.LanPort.ToString();
        TxtLanIp.Text = App.Lan.LocalIpAddress ?? LanServer.DetectPrimaryLanIp();

        ChkAutostart.IsChecked = AutostartService.IsAutostartEnabled();

        // Start Mode
        foreach (ComboBoxItem item in CmbStartMode.Items)
        {
            if (item.Tag?.ToString() == _settings.StartMode)
            {
                CmbStartMode.SelectedItem = item;
                break;
            }
        }

        // Minimize Mode
        foreach (ComboBoxItem item in CmbMinimizeMode.Items)
        {
            if (item.Tag?.ToString() == _settings.MinimizeMode)
            {
                CmbMinimizeMode.SelectedItem = item;
                break;
            }
        }

        // Theme Mode
        foreach (ComboBoxItem item in CmbTheme.Items)
        {
            if (item.Tag?.ToString() == _settings.ThemeMode)
            {
                CmbTheme.SelectedItem = item;
                break;
            }
        }

        RefreshPairedDevicesList();
        ListGuestLinks.ItemsSource = App.GuestLinks.GetActiveLinks();
    }

    private void RefreshPairedDevicesList()
    {
        ListPairedDevices.ItemsSource = App.Database.GetPairedDevices(includeRevoked: false);
    }

    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFolderDialog
        {
            Title = "Select QuickDrop Downloads Folder",
            InitialDirectory = Directory.Exists(TxtDownloadFolder.Text) ? TxtDownloadFolder.Text : null
        };

        if (ofd.ShowDialog() == true)
        {
            TxtDownloadFolder.Text = ofd.FolderName;
        }
    }

    private void BtnCopyLanIp_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtLanIp.Text))
        {
            try { System.Windows.Clipboard.SetText(TxtLanIp.Text); } catch { }
        }
    }

    private void ChkLanEnabled_Changed(object sender, RoutedEventArgs e)
    {
        TxtLanIp.Text = LanServer.DetectPrimaryLanIp();
    }

    private async void BtnRotateMaster_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            "Rotating the master key will immediately disconnect and revoke all previously paired phones, requiring them to scan the pairing QR code again.\n\nDo you want to continue?",
            "Confirm Master Key Rotation",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            var (newVersion, msg) = App.Security.RotateMasterKey(_settings);
            try
            {
                await App.Relay.SendJsonAsync(msg);
            }
            catch { }

            // The relay has revoked every guest token server-side; mirror that locally.
            App.GuestLinks.ClearAllLocal();

            RefreshPairedDevicesList();
            MessageBox.Show($"Master key rotated. New pairing version: {newVersion}.\nAll paired devices revoked.", "Security Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void BtnRevokeDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string deviceId)
        {
            App.Database.RevokeDevice(deviceId);
            var revokeMsg = new DeviceRevokeMessage { DeviceId = deviceId };
            try
            {
                await App.Relay.SendJsonAsync(revokeMsg);

                // Keep the relay authoritative: re-sync the device table so a stale
                // entry cannot be resurrected by a later reconnect.
                await App.Relay.SendHostHelloAsync();
            }
            catch { }

            RefreshPairedDevicesList();
        }
    }

    private void BtnCopyGuestLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            try { System.Windows.Clipboard.SetText(url); } catch { }
        }
    }

    private async void BtnRevokeGuestLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string token)
        {
            await App.GuestLinks.RevokeLinkAsync(token);
        }
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        // 1. Validation
        var pcName = TxtPcName.Text.Trim();
        if (string.IsNullOrEmpty(pcName)) pcName = Environment.MachineName;

        var workerUrl = TxtWorkerUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(workerUrl)) workerUrl = "http://127.0.0.1:8787";

        if (!Uri.TryCreate(workerUrl, UriKind.Absolute, out var workerUri) ||
            (workerUri.Scheme != Uri.UriSchemeHttp && workerUri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(workerUri.Host) ||
            !string.IsNullOrEmpty(workerUri.Query) ||
            !string.IsNullOrEmpty(workerUri.Fragment))
        {
            MessageBox.Show(
                "Relay URL must be a plain http:// or https:// address, for example https://quickdrop.example.workers.dev",
                "Invalid Relay URL",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            TxtWorkerUrl.Focus();
            return;
        }

        var downloadFolder = TxtDownloadFolder.Text.Trim();
        if (string.IsNullOrEmpty(downloadFolder))
        {
            downloadFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "QuickDrop");
        }

        try
        {
            Directory.CreateDirectory(downloadFolder);
            downloadFolder = Path.GetFullPath(downloadFolder);
        }
        catch
        {
            MessageBox.Show(
                "The selected download folder cannot be created or written to. Choose another folder.",
                "Invalid Download Folder",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(TxtLanPort.Text.Trim(), out int lanPort) || lanPort < 1024 || lanPort > 65535)
        {
            lanPort = 48290;
        }

        // 2. Accent Color
        string accent = "#0078D4";
        if (ColorGreen.IsChecked == true) accent = "#107C41";
        else if (ColorPurple.IsChecked == true) accent = "#5C2D91";
        else if (ColorOrange.IsChecked == true) accent = "#D83B01";
        else if (ColorTeal.IsChecked == true) accent = "#008272";

        // 3. Update Settings Object
        var oldWorkerUrl = _settings.WorkerBaseUrl;
        _settings.PcName = pcName;
        _settings.AccentColor = accent;
        _settings.WorkerBaseUrl = workerUrl;
        _settings.DownloadFolder = downloadFolder;
        _settings.DailySubfolders = ChkDailySubfolders.IsChecked == true;
        _settings.NotificationsEnabled = ChkNotifications.IsChecked == true;
        _settings.AutoCopyText = ChkAutoCopyText.IsChecked == true;
        _settings.StartWithWindows = ChkAutostart.IsChecked == true;

        if (CmbStartMode.SelectedItem is ComboBoxItem startItem)
            _settings.StartMode = startItem.Tag?.ToString() ?? "Tray";

        if (CmbMinimizeMode.SelectedItem is ComboBoxItem minItem)
            _settings.MinimizeMode = minItem.Tag?.ToString() ?? "Tray";

        var oldTheme = _settings.ThemeMode;
        if (CmbTheme.SelectedItem is ComboBoxItem themeItem)
            _settings.ThemeMode = themeItem.Tag?.ToString() ?? "System";

        var oldLanEnabled = _settings.LanEnabled;
        var oldLanPort = _settings.LanPort;
        _settings.LanEnabled = ChkLanEnabled.IsChecked == true;
        _settings.LanPort = lanPort;

        // 4. Save to Database
        App.Database.SaveSettings(_settings);

        // 5. Apply Autostart
        AutostartService.SetAutostart(_settings.StartWithWindows);

        // 6. Apply Dynamic ThemeMode & Accent Color
        App.ApplyTheme(_settings.ThemeMode, _settings.AccentColor);

        // 7. LAN Server state transition
        if (_settings.LanEnabled != oldLanEnabled || _settings.LanPort != oldLanPort)
        {
            await App.Lan.StopAsync();
            if (_settings.LanEnabled)
            {
                await App.Lan.StartAsync(_settings.LanPort);
                if (!App.Lan.IsRunning)
                {
                    MessageBox.Show(
                        $"The LAN server could not start on port {_settings.LanPort}. Another application may already be using it.",
                        "LAN Server",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }

        // 8. Reconnect the relay if the base URL changed; otherwise push the new
        //    identity (PC name / accent / pairing ticket hash) to the worker.
        if (!string.Equals(oldWorkerUrl, _settings.WorkerBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            await App.Relay.StopAsync();
            _ = App.Relay.StartAsync();
        }
        else
        {
            try
            {
                await App.Relay.SendHostHelloAsync(_settings);
            }
            catch { }
        }

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
