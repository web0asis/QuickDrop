using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;
using QuickDrop.Desktop.Services;
using QuickDrop.Desktop.Views;

namespace QuickDrop.Desktop;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Global\QuickDrop_SingleInstance_Mutex";
    private const string EventName = @"Global\QuickDrop_BringToFront_Event";

    private Mutex? _mutex;
    private EventWaitHandle? _bringToFrontEvent;
    private Thread? _eventListenerThread;
    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private System.Windows.Forms.ToolStripMenuItem? _menuMiniQrItem;
    private System.Windows.Forms.ToolStripMenuItem? _menuStatusItem;

    public static LocalDb Database { get; private set; } = null!;
    public static SecurityService Security { get; private set; } = null!;
    public static ToastService Toast { get; private set; } = null!;
    public static RelayClient Relay { get; private set; } = null!;
    public static LanServer Lan { get; private set; } = null!;
    public static TransferManager Transfers { get; private set; } = null!;
    public static GuestLinkService GuestLinks { get; private set; } = null!;

    public static MainWindow? MainWindowInstance { get; private set; }
    public static MiniQrWindow? MiniQr { get; private set; }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, nint min, nint max);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            LogException("AppDomain", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (s, args) =>
            LogException("Dispatcher", args.Exception);
        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            LogException("Task", args.Exception);
            args.SetObserved();
        };

        if (e.Args.Contains("--verify-windows"))
        {
            AttachConsole(-1);
            Console.WriteLine("[QuickDrop] Verifying single-file XAML window instantiation...");
            try
            {
                Database = new LocalDb();
                Security = new SecurityService(Database);
                Security.EnsureIdentityInitialized(Database.LoadSettings());
                Toast = new ToastService(Database);
                Relay = new RelayClient(Database, Security);
                Lan = new LanServer(Database, Security);
                Transfers = new TransferManager(Database, Relay, Lan, Toast);
                GuestLinks = new GuestLinkService(Database, Security, Relay, Transfers);

                Console.WriteLine("1. Instantiating MainWindow...");
                var mainWin = new MainWindow();
                mainWin.Show();
                Console.WriteLine("   ✓ MainWindow successfully loaded!");

                Console.WriteLine("2. Instantiating MiniQrWindow...");
                var miniWin = new MiniQrWindow();
                miniWin.Show();
                Console.WriteLine("   ✓ MiniQrWindow successfully loaded!");

                Console.WriteLine("3. Instantiating SettingsWindow...");
                var settingsWin = new SettingsWindow();
                settingsWin.Show();
                Console.WriteLine("   ✓ SettingsWindow successfully loaded!");

                mainWin.CloseExplicitly();
                miniWin.CloseExplicitly();
                settingsWin.Close();

                Console.WriteLine("[QuickDrop] ALL WINDOWS INSTANTIATED CLEANLY WITHOUT XAML PARSE ERRORS!");
                Environment.Exit(0);
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[QuickDrop] WINDOW VERIFICATION FAILED: {ex}");
                Environment.Exit(1);
                return;
            }
        }

        // 1. Single Instance Check via Named Mutex
        _mutex = new Mutex(true, MutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            // Another instance is already running: signal it to bring its window to the front
            try
            {
                using var bringToFront = EventWaitHandle.OpenExisting(EventName);
                bringToFront.Set();
            }
            catch { }

            Environment.Exit(0);
            return;
        }

        // Create named event to listen for secondary launches
        _bringToFrontEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        _eventListenerThread = new Thread(ListenForBringToFront)
        {
            IsBackground = true,
            Name = "QuickDrop_InstanceListener"
        };
        _eventListenerThread.Start();

        base.OnStartup(e);

        // Keep app alive in background even when all windows are closed/hidden
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 2. Initialize Core Services
        Database = new LocalDb();
        var settings = Database.LoadSettings();
        Security = new SecurityService(Database);
        settings = Security.EnsureIdentityInitialized(settings);

        Toast = new ToastService(Database);
        Relay = new RelayClient(Database, Security);
        Lan = new LanServer(Database, Security);
        Transfers = new TransferManager(Database, Relay, Lan, Toast);
        GuestLinks = new GuestLinkService(Database, Security, Relay, Transfers);

        Relay.DevicePaired += label =>
        {
            Toast.ShowInfoToast("Device Paired", $"Paired successfully with {label}");
            Current.Dispatcher.Invoke(() =>
            {
                MainWindowInstance?.RefreshHeaderAndQr();
                MiniQr?.RefreshQr();
            });
        };

        // 3. Built-in .NET 10 Fluent ThemeMode configuration & Semantic Theme Dictionary
        ApplyTheme(settings.ThemeMode, settings.AccentColor);

        // 4. Initialize Windows System Tray Icon
        InitializeSystemTray();

        // 5. Start Background Relay & LAN Servers
        _ = Relay.StartAsync();

        if (settings.LanEnabled)
        {
            _ = Lan.StartAsync(settings.LanPort);
        }

        // 6. Handle Initial Startup Mode
        bool isAutostart = e.Args.Contains("--autostart");
        if (!isAutostart)
        {
            switch (settings.StartMode)
            {
                case "MainWindow":
                    ShowMainWindow();
                    break;
                case "MiniQr":
                    ShowMiniQr();
                    break;
                default:
                    // "Tray" mode: stay silent in tray
                    break;
            }
        }

        // 7. Schedule post-startup Working Set Trim after JIT and initialization settle
        _ = Task.Run(async () =>
        {
            await Task.Delay(800);
            TrimWorkingSet();
            await Task.Delay(1500);
            TrimWorkingSet();
            await Task.Delay(2000);
            TrimWorkingSet();
        });
    }

    private void ListenForBringToFront()
    {
        while (_bringToFrontEvent != null)
        {
            try
            {
                _bringToFrontEvent.WaitOne();
                Dispatcher.Invoke(() =>
                {
                    ShowMainWindow();
                });
            }
            catch
            {
                break;
            }
        }
    }

    private void InitializeSystemTray()
    {
        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "QuickDrop",
            Visible = true
        };

        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/AppIcon.ico");
            var streamInfo = System.Windows.Application.GetResourceStream(iconUri);
            if (streamInfo != null)
            {
                using var stream = streamInfo.Stream;
                _notifyIcon.Icon = new System.Drawing.Icon(stream);
            }
            else
            {
                var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
                if (File.Exists(iconPath))
                {
                    _notifyIcon.Icon = new System.Drawing.Icon(iconPath);
                }
                else
                {
                    _notifyIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") ?? System.Drawing.SystemIcons.Application;
                }
            }
        }
        catch
        {
            _notifyIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") ?? System.Drawing.SystemIcons.Application;
        }

        var contextMenu = new System.Windows.Forms.ContextMenuStrip();

        var openItem = new System.Windows.Forms.ToolStripMenuItem("Open QuickDrop")
        {
            Font = new System.Drawing.Font(contextMenu.Font, System.Drawing.FontStyle.Bold)
        };
        openItem.Click += (s, e) => ShowMainWindow();

        _menuMiniQrItem = new System.Windows.Forms.ToolStripMenuItem("Floating Mini-QR");
        _menuMiniQrItem.Click += (s, e) => ToggleMiniQr();

        var sendFileItem = new System.Windows.Forms.ToolStripMenuItem("Send File...");
        sendFileItem.Click += (s, e) => SendFileFromPicker();

        var sendClipboardItem = new System.Windows.Forms.ToolStripMenuItem("Send Text from Clipboard");
        sendClipboardItem.Click += (s, e) => SendTextFromClipboard();

        _menuStatusItem = new System.Windows.Forms.ToolStripMenuItem("Status: Connecting...")
        {
            Enabled = false
        };

        var settingsItem = new System.Windows.Forms.ToolStripMenuItem("Settings...");
        settingsItem.Click += (s, e) => OpenSettings();

        var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (s, e) => ShutdownApp();

        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(_menuMiniQrItem);
        contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        contextMenu.Items.Add(sendFileItem);
        contextMenu.Items.Add(sendClipboardItem);
        contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        contextMenu.Items.Add(_menuStatusItem);
        contextMenu.Items.Add(settingsItem);
        contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        contextMenu.Opening += (s, e) =>
        {
            if (_menuMiniQrItem != null)
            {
                _menuMiniQrItem.Checked = MiniQr != null && MiniQr.IsVisible;
            }
            if (_menuStatusItem != null)
            {
                _menuStatusItem.Text = Relay.IsConnected
                    ? (Lan.IsRunning ? "Status: Connected (LAN)" : "Status: Connected (Online)")
                    : "Status: Disconnected";
            }
        };

        _notifyIcon.ContextMenuStrip = contextMenu;
        _notifyIcon.DoubleClick += (s, e) => ShowMainWindow();
        _notifyIcon.MouseClick += (s, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left)
            {
                ShowMainWindow();
            }
        };
    }

    public static void ShowMainWindow()
    {
        if (MainWindowInstance == null)
        {
            MainWindowInstance = new MainWindow();
            MainWindowInstance.Closed += (s, e) => MainWindowInstance = null;
        }

        MainWindowInstance.Show();
        if (MainWindowInstance.WindowState == WindowState.Minimized)
        {
            MainWindowInstance.WindowState = WindowState.Normal;
        }
        MainWindowInstance.Activate();
    }

    public static void ShowMiniQr()
    {
        if (MiniQr == null)
        {
            MiniQr = new MiniQrWindow();
            MiniQr.Closed += (s, e) => MiniQr = null;
        }
        MiniQr.Show();
        MiniQr.Activate();
    }

    public static void ToggleMiniQr()
    {
        if (MiniQr == null)
        {
            ShowMiniQr();
        }
        else if (MiniQr.IsVisible)
        {
            MiniQr.Hide();
        }
        else
        {
            MiniQr.Show();
            MiniQr.Activate();
        }
    }

    private static void OpenSettings()
    {
        ShowMainWindow();
        var settingsWin = new SettingsWindow
        {
            Owner = MainWindowInstance
        };
        settingsWin.ShowDialog();
        MainWindowInstance?.RefreshHeaderAndQr();
        MiniQr?.RefreshState();
    }

    private static void SendFileFromPicker()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Title = "Select Files to Send"
        };

        if (ofd.ShowDialog() == true)
        {
            var transport = (Database.LoadSettings().LanEnabled && Lan.IsRunning) ? "LAN" : "Internet";
            foreach (var file in ofd.FileNames)
            {
                _ = Transfers.OfferFileToPhoneAsync(file, transport);
            }
        }
    }

    private static void SendTextFromClipboard()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                var text = System.Windows.Clipboard.GetText().Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    var transport = (Database.LoadSettings().LanEnabled && Lan.IsRunning) ? "LAN" : "Internet";
                    _ = Transfers.SendTextToPhoneAsync(text, transport);
                }
            }
        }
        catch { }
    }

    public static bool IsDarkTheme { get; private set; } = true;

    public static void ApplyTheme(string themeMode, string? accentColorHex = null)
    {
        bool useDark = themeMode switch
        {
            "Light" => false,
            "Dark" => true,
            _ => DetectSystemDarkTheme()
        };

        IsDarkTheme = useDark;

        var themeUri = useDark
            ? new Uri("pack://application:,,,/Themes/ThemeDark.xaml")
            : new Uri("pack://application:,,,/Themes/ThemeLight.xaml");

        var newThemeDict = new ResourceDictionary { Source = themeUri };

        // Replace only our ThemeDark/ThemeLight dictionary by URI
        var merged = Current.Resources.MergedDictionaries;
        int themeIndex = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            var src = merged[i].Source?.OriginalString;
            if (src != null && (src.Contains("ThemeDark.xaml", StringComparison.OrdinalIgnoreCase) ||
                                src.Contains("ThemeLight.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                themeIndex = i;
                break;
            }
        }
        if (themeIndex >= 0) merged[themeIndex] = newThemeDict;
        else merged.Insert(0, newThemeDict);

        // Apply custom Accent Color dynamically if present
        if (!string.IsNullOrEmpty(accentColorHex))
        {
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(accentColorHex);
                var hoverColor = Color.FromArgb(color.A, (byte)Math.Min(255, color.R + 35), (byte)Math.Min(255, color.G + 35), (byte)Math.Min(255, color.B + 35));
                var pressedColor = Color.FromArgb(color.A, (byte)Math.Max(0, color.R - 25), (byte)Math.Max(0, color.G - 25), (byte)Math.Max(0, color.B - 25));
                var subtleColor = Color.FromArgb(0x28, color.R, color.G, color.B);

                Current.Resources["AccentPrimary"] = new SolidColorBrush(color);
                Current.Resources["AccentHover"] = new SolidColorBrush(hoverColor);
                Current.Resources["AccentPressed"] = new SolidColorBrush(pressedColor);
                Current.Resources["AccentSubtle"] = new SolidColorBrush(subtleColor);
                Current.Resources["DefaultAccentBrush"] = new SolidColorBrush(color);
            }
            catch { }
        }

    }

    public static bool DetectSystemDarkTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int lightVal)
            {
                return lightVal == 0;
            }
        }
        catch { }
        return true;
    }

    public static void ToggleTheme()
    {
        var settings = Database.LoadSettings();
        var nextMode = IsDarkTheme ? "Light" : "Dark";
        settings.ThemeMode = nextMode;
        Database.SaveSettings(settings);
        ApplyTheme(nextMode, settings.AccentColor);
        MainWindowInstance?.UpdateThemeToggleIcon();
    }

    public static void ShutdownApp()
    {
        if (Current is App app)
        {
            if (app._notifyIcon != null)
            {
                app._notifyIcon.Visible = false;
                app._notifyIcon.Dispose();
                app._notifyIcon = null;
            }

            MainWindowInstance?.CloseExplicitly();
            MiniQr?.CloseExplicitly();

            Current.Shutdown();
        }
    }

    /// <summary>
    /// Writes unexpected exceptions to %LOCALAPPDATA%\QuickDrop\logs\error.log without
    /// including credentials, tokens, or message contents.
    /// </summary>
    private static void LogException(string source, Exception? ex)
    {
        try
        {
            var folder = QuickDrop.Desktop.Data.AppPaths.LogDirectory;
            Directory.CreateDirectory(folder);

            var line = $"[{DateTime.UtcNow:O}] [{source}] {ex?.GetType().FullName}: {ex?.Message}{Environment.NewLine}{ex?.StackTrace}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(folder, "error.log"), line);
        }
        catch { }
    }

    /// <summary>
    /// Memory Hygiene routine: trims working set to keep background RAM under 25 MB.
    /// Uses nint (-1) as required on x64.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (nint)(-1), (nint)(-1));
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        try { Transfers?.Dispose(); } catch { }
        try { GuestLinks?.Dispose(); } catch { }
        try { Relay?.Dispose(); } catch { }
        try { Lan?.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { Database?.Dispose(); } catch { }

        _bringToFrontEvent?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();

        base.OnExit(e);
    }
}
