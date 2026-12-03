using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;

namespace QuickDrop.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TransferItem> _allTransfers = [];
    private TransferItem? _selectedItem;
    private bool _isClosingExplicitly = false;
    private SettingsWindow? _settingsWindow;
    private enum MainWindowMode { Net, Lan }
    private MainWindowMode _currentMode = MainWindowMode.Net;
    private string _currentPairUrl = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        WireEvents();
        UpdateThemeToggleIcon();
        RefreshHeaderAndQr();
        LoadTransfersFromDb();
        Loaded += (s, e) => { _ = Task.Delay(500).ContinueWith(_ => App.TrimWorkingSet()); };
        Closed += (s, e) => UnwireEvents();
    }

    private void WireEvents()
    {
        App.Relay.Connected += OnRelayConnected;
        App.Relay.Disconnected += OnRelayDisconnected;

        App.Transfers.TransferAdded += OnTransferAdded;
        App.Transfers.TransferProgress += OnTransferProgress;
        App.Transfers.TransferCompleted += OnTransferCompleted;
    }

    private void UnwireEvents()
    {
        App.Relay.Connected -= OnRelayConnected;
        App.Relay.Disconnected -= OnRelayDisconnected;

        App.Transfers.TransferAdded -= OnTransferAdded;
        App.Transfers.TransferProgress -= OnTransferProgress;
        App.Transfers.TransferCompleted -= OnTransferCompleted;
    }

    public void RefreshHeaderAndQr()
    {
        var settings = App.Database.LoadSettings();
        TopPcName.Text = string.IsNullOrWhiteSpace(settings.PcName) ? Environment.MachineName : settings.PcName;

        // Auto-fallback to NET if LAN was turned off in Settings
        if (_currentMode == MainWindowMode.Lan && (!settings.LanEnabled || !App.Lan.IsRunning))
        {
            _currentMode = MainWindowMode.Net;
        }

        string pairUrl;
        if (_currentMode == MainWindowMode.Lan && settings.LanEnabled && App.Lan.IsRunning)
        {
            TopTransportText.Text = "LAN";
            TopTransportPill.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x41));
            TopTransportPill.ToolTip = "Local LAN Mode active. Click to switch to Internet (NET) mode.";

            var lanIp = App.Lan.LocalIpAddress ?? LanServer.DetectPrimaryLanIp();
            pairUrl = $"http://{lanIp}:{settings.LanPort}/?pair=1&pc={settings.PcId}&key={Uri.EscapeDataString(settings.PairTicket)}&name={Uri.EscapeDataString(settings.PcName)}&v={settings.PairingVersion}&color={Uri.EscapeDataString(settings.AccentColor ?? "#0078D4")}&mode=lan";
        }
        else
        {
            TopTransportText.Text = "NET";
            TopTransportPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(settings.AccentColor ?? "#0078D4"));
            TopTransportPill.ToolTip = (settings.LanEnabled && App.Lan.IsRunning)
                ? "Internet (NET) mode active. Click to switch to Local LAN mode."
                : "Internet (NET) mode active. Enable Local LAN in Settings to allow direct Wi-Fi transfers.";

            pairUrl = $"{settings.WorkerBaseUrl.TrimEnd('/')}/?pair=1&pc={settings.PcId}&key={Uri.EscapeDataString(settings.PairTicket)}&name={Uri.EscapeDataString(settings.PcName)}&v={settings.PairingVersion}&color={Uri.EscapeDataString(settings.AccentColor ?? "#0078D4")}&mode=internet";
        }

        _currentPairUrl = pairUrl;
        StageQrImage.Source = QrService.GenerateQrBitmap(pairUrl, 8);
    }

    private void TopTransportPill_Click(object sender, MouseButtonEventArgs e)
    {
        var settings = App.Database.LoadSettings();
        if (_currentMode == MainWindowMode.Net)
        {
            if (settings.LanEnabled && App.Lan.IsRunning)
            {
                _currentMode = MainWindowMode.Lan;
            }
            else
            {
                MessageBox.Show(
                    "Local LAN mode is currently disabled.\n\nTo enable Gigabit direct Wi-Fi transfers, open Settings -> LAN Mode and enable 'Local LAN Server'.",
                    "LAN Mode Disabled",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
        }
        else
        {
            _currentMode = MainWindowMode.Net;
        }

        RefreshHeaderAndQr();
    }

    private void OnRelayConnected()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            TopStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x41)); // Green
            TopStatusDot.ToolTip = "Relay Connected (Online)";
            TopStatusGlow.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x41));
            TopStatusGlow.Visibility = Visibility.Visible;
            if (StatusErrorPill != null) StatusErrorPill.Visibility = Visibility.Collapsed;
        });
    }

    private void OnRelayDisconnected(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            TopStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xD8, 0x3B, 0x01)); // Red
            TopStatusDot.ToolTip = $"Disconnected from Relay: {reason}";
            TopStatusGlow.Fill = new SolidColorBrush(Color.FromRgb(0xD8, 0x3B, 0x01));
            if (StatusErrorPill != null)
            {
                StatusErrorPill.Visibility = Visibility.Visible;
                StatusErrorText.Text = "Offline";
                StatusErrorPill.ToolTip = $"Relay Connection Error: {reason}";
            }
        });
    }

    private void LoadTransfersFromDb()
    {
        _allTransfers.Clear();
        var list = App.Database.GetTransfers(200);
        foreach (var t in list)
        {
            _allTransfers.Add(t);
        }

        ApplyFilter();
        UpdateTabCounts();

        HistoryList.SelectedIndex = -1;
        SelectTransferItem(null);
    }

    private void OnTransferAdded(TransferItem item)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            _allTransfers.Insert(0, item);
            ApplyFilter();
            UpdateTabCounts();
            HistoryList.SelectedItem = item;
            SelectTransferItem(item);
        });
    }

    private void OnTransferProgress(string transferId, int percent, long bytes)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            var match = _allTransfers.FirstOrDefault(t => t.TransferId == transferId);
            if (match != null)
            {
                match.ProgressPercent = percent;
                match.BytesTransferred = bytes;
            }
        });
    }

    private void OnTransferCompleted(string transferId, string status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            var match = _allTransfers.FirstOrDefault(t => t.TransferId == transferId);
            if (match != null)
            {
                match.Status = status;
                if (_selectedItem?.TransferId == transferId)
                {
                    SelectTransferItem(match);
                }
            }
            UpdateTabCounts();
        });
    }

    private void UpdateTabCounts()
    {
        int all = _allTransfers.Count;
        int rec = _allTransfers.Count(t => t.IsReceived);
        int sent = _allTransfers.Count(t => !t.IsReceived);

        TabAll.Content = $"All ({all})";
        TabReceived.Content = $"Received ({rec})";
        TabSent.Content = $"Sent ({sent})";
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (HistoryList == null) return;

        if (TabReceived?.IsChecked == true)
        {
            HistoryList.ItemsSource = _allTransfers.Where(t => t.IsReceived).ToList();
        }
        else if (TabSent?.IsChecked == true)
        {
            HistoryList.ItemsSource = _allTransfers.Where(t => !t.IsReceived).ToList();
        }
        else
        {
            HistoryList.ItemsSource = _allTransfers;
        }
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is TransferItem item)
        {
            SelectTransferItem(item);
        }
        else
        {
            SelectTransferItem(null);
        }
    }

    private void SelectTransferItem(TransferItem? item)
    {
        _selectedItem = item;

        // Reset all stages and contextual panels
        ActionStripBorder.Visibility = Visibility.Collapsed;
        PreviewStageBorder.Visibility = Visibility.Collapsed;
        StageEmptyState.Visibility = Visibility.Collapsed;
        StageTextState.Visibility = Visibility.Collapsed;
        StageImageState.Visibility = Visibility.Collapsed;
        StageFileState.Visibility = Visibility.Collapsed;
        TextActionsPanel.Visibility = Visibility.Collapsed;
        FileActionsPanel.Visibility = Visibility.Collapsed;
        MissingFileBadge.Visibility = Visibility.Collapsed;
        BtnContextOpenLink.Visibility = Visibility.Collapsed;
        ImageStagePreview.Source = null;

        if (item == null)
        {
            PreviewStageBorder.Visibility = Visibility.Visible;
            StageEmptyState.Visibility = Visibility.Visible;
            return;
        }

        if (item.IsText)
        {
            PreviewStageBorder.Visibility = Visibility.Visible;
            ActionStripBorder.Visibility = Visibility.Visible;
            StageTextState.Visibility = Visibility.Visible;
            TextActionsPanel.Visibility = Visibility.Visible;

            TextStageMeta.Text = $"Text Note • from {item.DeviceLabel} • {item.FormattedTime}";
            TextStageCharCount.Text = $"{item.TextContent?.Length ?? 0} chars";
            TextStageBox.Text = item.TextContent ?? string.Empty;

            var trimmed = item.TextContent?.Trim();
            var isUrl = !string.IsNullOrWhiteSpace(trimmed) &&
                        (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            BtnContextOpenLink.Visibility = isUrl ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        else if (item.IsImage)
        {
            PreviewStageBorder.Visibility = Visibility.Visible;
            ActionStripBorder.Visibility = Visibility.Visible;
            StageImageState.Visibility = Visibility.Visible;
            FileActionsPanel.Visibility = Visibility.Visible;

            ImageStageMeta.Text = $"{item.FileName} • {item.FormattedSize} • from {item.DeviceLabel} • {item.FormattedTime}";
            ImageStageError.Visibility = Visibility.Collapsed;

            if (item.FileExistsOnDisk)
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(item.FilePath!);
                    bmp.EndInit();
                    bmp.Freeze();
                    ImageStagePreview.Source = bmp;
                    BtnContextOpenFile.IsEnabled = true;
                    BtnContextOpenFolder.IsEnabled = true;
                }
                catch
                {
                    ImageStageError.Visibility = Visibility.Visible;
                }
            }
            else if (!item.IsInProgress)
            {
                MissingFileBadge.Visibility = Visibility.Visible;
                BtnContextOpenFile.IsEnabled = false;
                BtnContextOpenFolder.IsEnabled = false;
            }
            else
            {
                BtnContextOpenFile.IsEnabled = false;
                BtnContextOpenFolder.IsEnabled = false;
            }
        }
        else // Non-image file card
        {
            PreviewStageBorder.Visibility = Visibility.Visible;
            ActionStripBorder.Visibility = Visibility.Visible;
            StageFileState.Visibility = Visibility.Visible;
            FileActionsPanel.Visibility = Visibility.Visible;

            FileStageName.Text = item.FileName ?? "File";
            FileStageSize.Text = item.IsInProgress
                ? $"{item.FormattedSize} • Downloading ({item.ProgressPercent}%) • from {item.DeviceLabel}"
                : $"{item.FormattedSize} • from {item.DeviceLabel}";

            var ext = Path.GetExtension(item.FileName ?? "")?.TrimStart('.').ToUpperInvariant();
            var typeLabel = string.IsNullOrEmpty(ext) ? "File" : $"{ext} File";
            FileStageMeta.Text = $"{typeLabel} • {item.FormattedTime}";

            FileStageIcon.Source = ShellIconHelper.GetFileIcon(item.FilePath);

            if (!item.FileExistsOnDisk && !item.IsInProgress)
            {
                MissingFileBadge.Visibility = Visibility.Visible;
                BtnContextOpenFile.IsEnabled = false;
                BtnContextOpenFolder.IsEnabled = false;
            }
            else
            {
                BtnContextOpenFile.IsEnabled = item.FileExistsOnDisk;
                BtnContextOpenFolder.IsEnabled = item.FileExistsOnDisk;
            }
        }
    }

    // --- Context Action Button Handlers ---

    private void BtnRowCopy_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is TransferItem item && !string.IsNullOrEmpty(item.TextContent))
        {
            try
            {
                System.Windows.Clipboard.SetText(item.TextContent);
                var originalContent = btn.Content;
                btn.Content = "Copied";
                btn.IsEnabled = false;
                _ = Task.Delay(1200).ContinueWith(_ => Dispatcher.Invoke(() =>
                {
                    btn.Content = originalContent;
                    btn.IsEnabled = true;
                }));
            }
            catch { }
        }
    }

    private void BtnContextCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.TextContent != null)
        {
            try
            {
                System.Windows.Clipboard.SetText(_selectedItem.TextContent);
                BtnContextCopy.Content = "✓ Copied!";
                _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.Invoke(() => BtnContextCopy.Content = "📋 Copy"));
            }
            catch { }
        }
    }

    private void BtnContextOpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.TextContent != null)
        {
            var match = Regex.Match(_selectedItem.TextContent.Trim(), @"https?://\S+");
            if (match.Success &&
                Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
                catch { }
            }
        }
    }

    private async void BtnContextSaveTxt_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.TextContent == null) return;

        var sfd = new SaveFileDialog
        {
            Filter = "Text Documents (*.txt)|*.txt|All Files (*.*)|*.*",
            FileName = $"note_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };

        if (sfd.ShowDialog() == true)
        {
            await App.Transfers.SaveTextToFileAsync(_selectedItem.TextContent, sfd.FileName);
            _selectedItem.FilePath = sfd.FileName;
            _selectedItem.FileName = Path.GetFileName(sfd.FileName);
            App.Database.UpdateTransferStatus(_selectedItem.TransferId, _selectedItem.Status, sfd.FileName);
            SelectTransferItem(_selectedItem);
        }
    }

    private void BtnContextOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.FilePath != null && File.Exists(_selectedItem.FilePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo(_selectedItem.FilePath) { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void BtnContextOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.FilePath != null && File.Exists(_selectedItem.FilePath))
        {
            try
            {
                Process.Start("explorer.exe", $"/select,\"{_selectedItem.FilePath}\"");
            }
            catch { }
        }
    }

    private void BtnCopyPairLink_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Database.LoadSettings();
        var pairUrl = string.IsNullOrEmpty(_currentPairUrl)
            ? $"{settings.WorkerBaseUrl.TrimEnd('/')}/?pair=1&pc={settings.PcId}&key={Uri.EscapeDataString(settings.PairTicket)}&name={Uri.EscapeDataString(settings.PcName)}&v={settings.PairingVersion}&color={Uri.EscapeDataString(settings.AccentColor ?? "#0078D4")}"
            : _currentPairUrl;
        try
        {
            System.Windows.Clipboard.SetText(pairUrl);
            BtnCopyPairLink.Content = "✓ Link Copied!";
            _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.Invoke(() => BtnCopyPairLink.Content = "🔗 Copy Pairing Link"));
        }
        catch { }
    }

    private void BtnClosePreview_Click(object sender, RoutedEventArgs e)
    {
        HistoryList.SelectedItem = null;
        SelectTransferItem(null);
    }

    private void BtnShowQrCode_Click(object sender, RoutedEventArgs e)
    {
        HistoryList.SelectedItem = null;
        SelectTransferItem(null);
    }

    // --- Window Controls ---

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleTheme();
        UpdateThemeToggleIcon();
    }

    public void UpdateThemeToggleIcon()
    {
        if (ThemeTogglePath != null)
        {
            ThemeTogglePath.Data = (Geometry)FindResource(App.IsDarkTheme ? "IconSun" : "IconMoon");
            BtnThemeToggle.ToolTip = App.IsDarkTheme ? "Switch to Light Theme" : "Switch to Dark Theme";
        }
    }

    private void BtnMiniQrToggle_Click(object sender, RoutedEventArgs e)
    {
        // If an item is selected or preview stage is showing item details, toggle back to QR code in MainWindow
        if (HistoryList.SelectedItem != null || StageEmptyState.Visibility != Visibility.Visible)
        {
            HistoryList.SelectedItem = null;
            SelectTransferItem(null);
        }
        else
        {
            // Already showing QR code in MainWindow: toggle floating Mini-QR widget
            App.ToggleMiniQr();
        }
    }

    private void HistoryItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item.IsSelected)
        {
            // If clicking a child button (e.g. Copy or Cancel), allow the button click to handle it
            if (e.OriginalSource is DependencyObject dep && FindVisualParent<System.Windows.Controls.Button>(dep) != null)
            {
                return;
            }

            // Clicked already-selected item -> deselect and return to QR Code stage
            HistoryList.SelectedItem = null;
            SelectTransferItem(null);
            e.Handled = true;
        }
    }

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        var parent = VisualTreeHelper.GetParent(child);
        while (parent != null)
        {
            if (parent is T typed) return typed;
            parent = VisualTreeHelper.GetParent(parent);
        }
        return null;
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow == null || !_settingsWindow.IsLoaded)
        {
            _settingsWindow = new SettingsWindow();
            _settingsWindow.Owner = this;
            _settingsWindow.Closed += (s, ev) =>
            {
                _settingsWindow = null;
                UpdateThemeToggleIcon();
                RefreshHeaderAndQr();
                App.MiniQr?.RefreshState();
            };
            _settingsWindow.ShowDialog();
        }
        else
        {
            _settingsWindow.Activate();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Database.LoadSettings();
        Hide();
        ImageStagePreview.Source = null;
        App.TrimWorkingSet();

        if (settings.MinimizeMode == "MiniQr")
        {
            App.ShowMiniQr();
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            var settings = App.Database.LoadSettings();
            WindowState = WindowState.Normal;
            Hide();
            ImageStagePreview.Source = null;
            App.TrimWorkingSet();

            if (settings.MinimizeMode == "MiniQr")
            {
                App.ShowMiniQr();
            }
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        ImageStagePreview.Source = null;
        App.TrimWorkingSet();
    }

    // --- Clear History Confirmation Bar ---

    private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmBar.Visibility = Visibility.Visible;
    }

    private void BtnConfirmClear_Click(object sender, RoutedEventArgs e)
    {
        bool deleteFiles = ChkDeleteFilesFromDisk.IsChecked == true;
        App.Database.ClearTransfers(deleteFiles);
        ClearConfirmBar.Visibility = Visibility.Collapsed;
        LoadTransfersFromDb();
    }

    private void BtnCancelClear_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmBar.Visibility = Visibility.Collapsed;
    }

    private async void BtnCancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tid)
        {
            await App.Transfers.CancelTransferAsync(tid);
        }
    }

    // --- Right-Click Context Menu on History Items ---

    private void MenuHistoryOpen_Click(object sender, RoutedEventArgs e) => BtnContextOpenFile_Click(sender, e);
    private void MenuHistoryOpenFolder_Click(object sender, RoutedEventArgs e) => BtnContextOpenFolder_Click(sender, e);
    private void MenuHistoryCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem?.IsText == true)
        {
            if (!string.IsNullOrEmpty(_selectedItem.TextContent)) { try { System.Windows.Clipboard.SetText(_selectedItem.TextContent); } catch { } }
        }
        else if (_selectedItem?.FilePath != null)
        {
            try { System.Windows.Clipboard.SetText(_selectedItem.FilePath); } catch { }
        }
    }

    private void MenuHistoryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            App.Database.DeleteTransfer(_selectedItem.TransferId);
            _allTransfers.Remove(_selectedItem);
            ApplyFilter();
            UpdateTabCounts();
            SelectTransferItem(_allTransfers.FirstOrDefault());
        }
    }

    // --- Bottom Dock Send & Attach ---

    private void SendTextInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            BtnSend_Click(sender, e);
            e.Handled = true;
        }
    }

    private async void BtnSend_Click(object sender, RoutedEventArgs e)
    {
        var text = SendTextInput.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;

        SendTextInput.Clear();
        var transport = (App.Database.LoadSettings().LanEnabled && App.Lan.IsRunning) ? "LAN" : "Internet";
        await App.Transfers.SendTextToPhoneAsync(text, transport);
    }

    private async void BtnAttachFile_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Select Files to Send"
        };

        if (ofd.ShowDialog() == true)
        {
            var transport = (App.Database.LoadSettings().LanEnabled && App.Lan.IsRunning) ? "LAN" : "Internet";
            foreach (var file in ofd.FileNames)
            {
                await App.Transfers.OfferFileToPhoneAsync(file, transport);
            }
        }
    }

    private void BtnGuestLink_Click(object sender, RoutedEventArgs e)
    {
        if (BtnGuestLink.ContextMenu != null)
        {
            BtnGuestLink.ContextMenu.PlacementTarget = BtnGuestLink;
            BtnGuestLink.ContextMenu.IsOpen = true;
        }
    }

    private async void MenuGuestDownload_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Select File for 1-Time Guest Download Link"
        };

        if (ofd.ShowDialog() == true)
        {
            try
            {
                var link = await App.GuestLinks.CreateDownloadLinkAsync(ofd.FileName, 15, requireOnline: true);
                if (link != null)
                {
                    try
                    {
                        System.Windows.Clipboard.SetText(link.Url);
                        MessageBox.Show($"Guest download link copied to clipboard!\n\nLink: {link.Url}\nExpires: in 15 minutes (1 download only)", "Guest Link Created", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    catch { }
                }
            }
            catch (InvalidOperationException ex)
            {
                MessageBox.Show(ex.Message, "Relay Offline", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async void MenuGuestUpload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var link = await App.GuestLinks.CreateUploadLinkAsync(15, requireOnline: true);
            if (link != null)
            {
                try
                {
                    System.Windows.Clipboard.SetText(link.Url);
                    MessageBox.Show($"Guest upload link copied to clipboard!\n\nLink: {link.Url}\nExpires: in 15 minutes", "Guest Link Created", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch { }
            }
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(ex.Message, "Relay Offline", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // --- Drag and Drop ---

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
            if (files != null && files.Length > 0)
            {
                var transport = (App.Database.LoadSettings().LanEnabled && App.Lan.IsRunning) ? "LAN" : "Internet";
                foreach (var file in files)
                {
                    if (File.Exists(file))
                    {
                        await App.Transfers.OfferFileToPhoneAsync(file, transport);
                    }
                }
            }
        }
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
            ImageStagePreview.Source = null;
            App.TrimWorkingSet();
        }
    }
}
