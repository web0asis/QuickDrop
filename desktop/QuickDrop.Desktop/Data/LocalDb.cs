using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Data;

public class LocalDb : IDisposable
{
    private readonly string _connectionString;
    private readonly string _dbPath;

    public LocalDb(string? customPath = null)
    {
        if (string.IsNullOrEmpty(customPath))
        {
            var folder = AppPaths.DataDirectory;
            Directory.CreateDirectory(folder);
            _dbPath = AppPaths.DatabaseFile;
        }
        else
        {
            var dir = Path.GetDirectoryName(customPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _dbPath = customPath;
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;

            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS paired_devices (
                device_id TEXT PRIMARY KEY,
                device_label TEXT NOT NULL,
                token_hash TEXT NOT NULL,
                last_transport TEXT NOT NULL,
                first_paired_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                is_revoked INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS transfers (
                transfer_id TEXT PRIMARY KEY,
                direction TEXT NOT NULL,
                kind TEXT NOT NULL,
                device_id TEXT,
                device_label TEXT NOT NULL,
                transport TEXT NOT NULL,
                text_content TEXT,
                file_name TEXT,
                file_path TEXT,
                file_size INTEGER,
                mime_type TEXT,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
        ";
        cmd.ExecuteNonQuery();
    }

    // --- Settings Operations ---
    public string GetSetting(string key, string defaultValue = "")
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = @key";
        cmd.Parameters.AddWithValue("@key", key);
        var result = cmd.ExecuteScalar();
        return result?.ToString() ?? defaultValue;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO settings (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = @value;
        ";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.ExecuteNonQuery();
    }

    public AppSettings LoadSettings()
    {
        var settings = new AppSettings();

        // Single connection + single query instead of ~20 round-trips on every UI tick.
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM settings";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                values[reader.GetString(0)] = reader.GetString(1);
            }
        }

        string Get(string key, string fallback) =>
            values.TryGetValue(key, out var v) ? v : fallback;

        settings.PcId = Get("pc_id", settings.PcId);
        settings.PcName = Get("pc_name", settings.PcName);
        settings.AccentColor = Get("accent_color", settings.AccentColor);
        settings.HostSecret = Get("host_secret", settings.HostSecret);
        if (!string.IsNullOrEmpty(settings.HostSecret))
        {
            var derived = Services.SecurityService.DerivePcId(settings.HostSecret);
            if (settings.PcId != derived)
            {
                settings.PcId = derived;
                SetSetting("pc_id", derived);
            }
        }
        settings.PairTicket = Get("pair_ticket", settings.PairTicket);
        if (int.TryParse(Get("pairing_version", "1"), out var pv)) settings.PairingVersion = pv;
        settings.WorkerBaseUrl = Get("worker_base_url", settings.WorkerBaseUrl);
        settings.DownloadFolder = Get("download_folder", settings.DownloadFolder);
        settings.ThemeMode = Get("theme_mode", settings.ThemeMode);
        settings.MinimizeMode = Get("minimize_mode", settings.MinimizeMode);
        settings.StartMode = Get("start_mode", settings.StartMode);
        settings.StartWithWindows = Get("start_with_windows", "0") == "1";
        settings.NotificationsEnabled = Get("notifications_enabled", "1") == "1";
        settings.AutoCopyText = Get("auto_copy_text", "0") == "1";
        settings.LanEnabled = Get("lan_enabled", "0") == "1";
        if (int.TryParse(Get("lan_port", "48290"), out var lp)) settings.LanPort = lp;
        settings.PauseReceiving = Get("pause_receiving", "0") == "1";
        settings.DailySubfolders = Get("daily_subfolders", "0") == "1";
        settings.MiniQrTopmost = Get("mini_qr_topmost", "1") == "1";
        if (double.TryParse(Get("mini_qr_opacity", "1.0"), out var op)) settings.MiniQrOpacity = op;
        if (double.TryParse(Get("mini_qr_x", ""), out var x)) settings.MiniQrX = x;
        if (double.TryParse(Get("mini_qr_y", ""), out var y)) settings.MiniQrY = y;
        return settings;
    }

    public void SaveSettings(AppSettings s)
    {
        if (!string.IsNullOrEmpty(s.HostSecret))
        {
            s.PcId = Services.SecurityService.DerivePcId(s.HostSecret);
        }

        var values = new (string Key, string Value)[]
        {
            ("pc_id", s.PcId),
            ("pc_name", s.PcName),
            ("accent_color", s.AccentColor),
            ("host_secret", s.HostSecret),
            ("pair_ticket", s.PairTicket),
            ("pairing_version", s.PairingVersion.ToString()),
            ("worker_base_url", s.WorkerBaseUrl),
            ("download_folder", s.DownloadFolder),
            ("theme_mode", s.ThemeMode),
            ("minimize_mode", s.MinimizeMode),
            ("start_mode", s.StartMode),
            ("start_with_windows", s.StartWithWindows ? "1" : "0"),
            ("notifications_enabled", s.NotificationsEnabled ? "1" : "0"),
            ("auto_copy_text", s.AutoCopyText ? "1" : "0"),
            ("lan_enabled", s.LanEnabled ? "1" : "0"),
            ("lan_port", s.LanPort.ToString()),
            ("pause_receiving", s.PauseReceiving ? "1" : "0"),
            ("daily_subfolders", s.DailySubfolders ? "1" : "0"),
            ("mini_qr_topmost", s.MiniQrTopmost ? "1" : "0"),
            ("mini_qr_opacity", s.MiniQrOpacity.ToString("0.00"))
        };

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        foreach (var (key, value) in values)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO settings (key, value) VALUES (@key, @value)
                ON CONFLICT(key) DO UPDATE SET value = @value;
            ";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.ExecuteNonQuery();
        }

        if (s.MiniQrX.HasValue)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO settings (key, value) VALUES ('mini_qr_x', @value) ON CONFLICT(key) DO UPDATE SET value = @value;";
            cmd.Parameters.AddWithValue("@value", s.MiniQrX.Value.ToString());
            cmd.ExecuteNonQuery();
        }
        if (s.MiniQrY.HasValue)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO settings (key, value) VALUES ('mini_qr_y', @value) ON CONFLICT(key) DO UPDATE SET value = @value;";
            cmd.Parameters.AddWithValue("@value", s.MiniQrY.Value.ToString());
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    // --- Paired Devices Operations ---
    public List<PairedDevice> GetPairedDevices(bool includeRevoked = false)
    {
        var list = new List<PairedDevice>();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeRevoked
            ? "SELECT device_id, device_label, token_hash, last_transport, first_paired_at, last_seen_at, is_revoked FROM paired_devices ORDER BY last_seen_at DESC"
            : "SELECT device_id, device_label, token_hash, last_transport, first_paired_at, last_seen_at, is_revoked FROM paired_devices WHERE is_revoked = 0 ORDER BY last_seen_at DESC";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PairedDevice
            {
                DeviceId = reader.GetString(0),
                DeviceLabel = reader.GetString(1),
                TokenHash = reader.GetString(2),
                LastTransport = reader.GetString(3),
                FirstPairedAt = reader.GetString(4),
                LastSeenAt = reader.GetString(5),
                IsRevoked = reader.GetInt32(6) == 1
            });
        }
        return list;
    }

    public void AddOrUpdatePairedDevice(PairedDevice dev)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO paired_devices (device_id, device_label, token_hash, last_transport, first_paired_at, last_seen_at, is_revoked)
            VALUES (@id, @label, @hash, @trans, @first, @last, @rev)
            ON CONFLICT(device_id) DO UPDATE SET
                device_label = @label,
                token_hash = @hash,
                last_transport = @trans,
                last_seen_at = @last,
                is_revoked = @rev;
        ";
        cmd.Parameters.AddWithValue("@id", dev.DeviceId);
        cmd.Parameters.AddWithValue("@label", dev.DeviceLabel);
        cmd.Parameters.AddWithValue("@hash", dev.TokenHash);
        cmd.Parameters.AddWithValue("@trans", dev.LastTransport);
        cmd.Parameters.AddWithValue("@first", dev.FirstPairedAt);
        cmd.Parameters.AddWithValue("@last", dev.LastSeenAt);
        cmd.Parameters.AddWithValue("@rev", dev.IsRevoked ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void RevokeDevice(string deviceId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE paired_devices SET is_revoked = 1 WHERE device_id = @id";
        cmd.Parameters.AddWithValue("@id", deviceId);
        cmd.ExecuteNonQuery();
    }

    public void RevokeAllDevices()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE paired_devices SET is_revoked = 1";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Constant-time validation of a device credential against the stored hash.
    /// Revoked devices are always rejected.
    /// </summary>
    public bool IsDeviceAuthorized(string? deviceId, string? deviceToken)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(deviceToken)) return false;
        if (deviceId.Length > 128 || deviceToken.Length > 256) return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT token_hash, is_revoked FROM paired_devices WHERE device_id = @id";
        cmd.Parameters.AddWithValue("@id", deviceId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return false;
        if (reader.GetInt32(1) == 1) return false;

        var storedHash = reader.GetString(0);
        var incomingHash = Services.SecurityService.HashToken(deviceToken);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(storedHash),
            Encoding.UTF8.GetBytes(incomingHash));
    }

    // --- Transfers Operations ---
    public List<TransferItem> GetTransfers(int limit = 100)
    {
        var list = new List<TransferItem>();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT transfer_id, direction, kind, device_id, device_label, transport, 
                   text_content, file_name, file_path, file_size, mime_type, status, created_at
            FROM transfers
            ORDER BY created_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TransferItem
            {
                TransferId = reader.GetString(0),
                Direction = reader.GetString(1),
                Kind = reader.GetString(2),
                DeviceId = reader.IsDBNull(3) ? null : reader.GetString(3),
                DeviceLabel = reader.GetString(4),
                Transport = reader.GetString(5),
                TextContent = reader.IsDBNull(6) ? null : reader.GetString(6),
                FileName = reader.IsDBNull(7) ? null : reader.GetString(7),
                FilePath = reader.IsDBNull(8) ? null : reader.GetString(8),
                FileSize = reader.IsDBNull(9) ? null : reader.GetInt64(9),
                MimeType = reader.IsDBNull(10) ? null : reader.GetString(10),
                Status = reader.GetString(11),
                CreatedAt = reader.GetString(12)
            });
        }
        return list;
    }

    public void AddTransfer(TransferItem item)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO transfers (transfer_id, direction, kind, device_id, device_label, transport, text_content, file_name, file_path, file_size, mime_type, status, created_at)
            VALUES (@id, @dir, @kind, @devId, @devLabel, @trans, @text, @fname, @fpath, @fsize, @mime, @status, @created)
            ON CONFLICT(transfer_id) DO UPDATE SET
                status = @status,
                file_path = COALESCE(@fpath, file_path),
                file_size = COALESCE(@fsize, file_size);
        ";
        cmd.Parameters.AddWithValue("@id", item.TransferId);
        cmd.Parameters.AddWithValue("@dir", item.Direction);
        cmd.Parameters.AddWithValue("@kind", item.Kind);
        cmd.Parameters.AddWithValue("@devId", (object?)item.DeviceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@devLabel", item.DeviceLabel);
        cmd.Parameters.AddWithValue("@trans", item.Transport);
        cmd.Parameters.AddWithValue("@text", (object?)item.TextContent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fname", (object?)item.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fpath", (object?)item.FilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fsize", (object?)item.FileSize ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@mime", (object?)item.MimeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", item.Status);
        cmd.Parameters.AddWithValue("@created", item.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    public void UpdateTransferStatus(string transferId, string status, string? filePath = null)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE transfers 
            SET status = @status,
                file_path = COALESCE(@fpath, file_path)
            WHERE transfer_id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", transferId);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@fpath", (object?)filePath ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void DeleteTransfer(string transferId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM transfers WHERE transfer_id = @id";
        cmd.Parameters.AddWithValue("@id", transferId);
        cmd.ExecuteNonQuery();
    }

    public void ClearTransfers(bool deleteFilesFromDisk, string? allowedFolder = null)
    {
        if (deleteFilesFromDisk)
        {
            // Only ever delete files that QuickDrop itself received. Never delete the user's
            // original files that were offered/sent from this PC.
            var baseFolder = !string.IsNullOrEmpty(allowedFolder) ? allowedFolder : LoadSettings().DownloadFolder;
            var downloadFolder = Path.GetFullPath(baseFolder);
            var transfers = GetTransfers(10_000);
            foreach (var t in transfers)
            {
                if (t.Direction != "Received" || string.IsNullOrEmpty(t.FilePath)) continue;

                try
                {
                    var fullPath = Path.GetFullPath(t.FilePath);
                    var relative = Path.GetRelativePath(downloadFolder, fullPath);
                    if (relative.StartsWith("..") || Path.IsPathRooted(relative)) continue;
                    if (File.Exists(fullPath)) File.Delete(fullPath);
                }
                catch { /* ignore disk delete errors */ }
            }
        }

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM transfers";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        // Sqlite connection pooling cleanup if needed
    }
}
