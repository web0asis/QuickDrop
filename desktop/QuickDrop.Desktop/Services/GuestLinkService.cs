using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using QuickDrop.Desktop.Data;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Desktop.Services;

public class ActiveGuestLink
{
    public string Token { get; set; } = string.Empty;
    public string Scope { get; set; } = "upload_only";
    public string ScopeDisplay => Scope == "single_download" ? "1-Time Download" : "15m Upload";
    public string Url { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public long? FileSize { get; set; }
    public string? TransferId { get; set; }
    public string? MimeType { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int DownloadsLeft { get; set; } = 1;
    public int MaxDownloads { get; set; } = 1;

    public string Countdown
    {
        get
        {
            var remaining = ExpiresAt - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return "Expired";
            return remaining.TotalHours >= 1
                ? $"{(int)remaining.TotalHours}h {remaining.Minutes}m"
                : $"{remaining.Minutes}m {remaining.Seconds:D2}s";
        }
    }
}

public class GuestLinkService : IDisposable
{
    private readonly LocalDb _db;
    private readonly SecurityService _security;
    private readonly IGuestRelay _relay;
    private readonly TransferManager _transfers;
    private readonly ConcurrentDictionary<string, ActiveGuestLink> _links = new();
    private readonly DispatcherTimer _timer;
    private bool _isDisposed;

    public event Action? LinksChanged;

    public GuestLinkService(LocalDb db, SecurityService security, IGuestRelay relay, TransferManager transfers)
    {
        _db = db;
        _security = security;
        _relay = relay;
        _transfers = transfers;

        _relay.Connected += OnRelayConnected;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (s, e) => PruneExpired();
        _timer.Start();
    }

    public List<ActiveGuestLink> GetActiveLinks()
    {
        return _links.Values.OrderBy(l => l.ExpiresAt).ToList();
    }

    private void EnsureRelayAvailable()
    {
        if (!_relay.IsConnected)
        {
            throw new InvalidOperationException(
                "The relay is offline. QuickDrop will reconnect automatically; try again once the status dot is green.");
        }
    }

    public async Task<ActiveGuestLink> CreateUploadLinkAsync(int expireMinutes = 15, bool requireOnline = true)
    {
        if (requireOnline) EnsureRelayAvailable();

        var settings = _db.LoadSettings();
        var token = _security.CreateGuestToken(settings.PcId);
        var expiresAtUtc = DateTime.UtcNow.AddMinutes(expireMinutes);
        var url = $"{settings.WorkerBaseUrl.TrimEnd('/')}/g/{token}";

        var link = new ActiveGuestLink
        {
            Token = token,
            Scope = "upload_only",
            Url = url,
            ExpiresAt = expiresAtUtc,
            DownloadsLeft = 99,
            MaxDownloads = 99
        };

        await _relay.SendJsonAsync(BuildCreateMessage(link));

        _links[token] = link;
        LinksChanged?.Invoke();
        return link;
    }

    public async Task<ActiveGuestLink?> CreateDownloadLinkAsync(string filePath, int expireMinutes = 15, bool requireOnline = true)
    {
        if (!File.Exists(filePath)) return null;

        if (requireOnline) EnsureRelayAvailable();

        var fi = new FileInfo(filePath);
        var settings = _db.LoadSettings();
        var token = _security.CreateGuestToken(settings.PcId);
        var transferId = Guid.NewGuid().ToString();
        var expiresAtUtc = DateTime.UtcNow.AddMinutes(expireMinutes);
        var url = $"{settings.WorkerBaseUrl.TrimEnd('/')}/g/{token}";

        _transfers.RegisterOfferedFile(transferId, filePath);

        var link = new ActiveGuestLink
        {
            Token = token,
            Scope = "single_download",
            Url = url,
            FileName = fi.Name,
            FileSize = fi.Length,
            TransferId = transferId,
            MimeType = TransferManager.GetMimeType(fi.Extension),
            ExpiresAt = expiresAtUtc,
            DownloadsLeft = 1,
            MaxDownloads = 1
        };

        await _relay.SendJsonAsync(BuildCreateMessage(link));

        _links[token] = link;
        LinksChanged?.Invoke();
        return link;
    }

    private GuestCreateMessage BuildCreateMessage(ActiveGuestLink link)
    {
        var msg = new GuestCreateMessage
        {
            GuestToken = link.Token,
            Scope = link.Scope,
            ExpiresAt = new DateTimeOffset(link.ExpiresAt).ToUnixTimeMilliseconds(),
            MaxDownloads = link.MaxDownloads
        };

        if (link.Scope == "single_download" && !string.IsNullOrEmpty(link.TransferId))
        {
            var size = link.FileSize ?? 0;
            msg.TransferMeta = new FileMetaMessage
            {
                TransferId = link.TransferId,
                FileName = link.FileName ?? "file",
                FileSize = size,
                MimeType = link.MimeType ?? "application/octet-stream",
                TotalChunks = (int)Math.Ceiling((double)size / ProtocolConstants.ChunkSize),
                ChunkSize = ProtocolConstants.ChunkSize
            };
        }

        return msg;
    }

    /// <summary>
    /// Guest tokens live in Durable Object storage and survive a host reconnect, but
    /// re-registering keeps the host authoritative after relay restarts or room resets.
    /// </summary>
    private void OnRelayConnected()
    {
        if (_isDisposed) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var now = DateTime.UtcNow;
                foreach (var link in _links.Values)
                {
                    if (link.ExpiresAt <= now) continue;
                    try
                    {
                        await _relay.SendJsonAsync(BuildCreateMessage(link));
                    }
                    catch { }
                }
            }
            catch { }
        });
    }

    public async Task RevokeLinkAsync(string token)
    {
        if (_links.TryRemove(token, out _))
        {
            var revokeMsg = new GuestRevokeMessage
            {
                GuestToken = token
            };
            try { await _relay.SendJsonAsync(revokeMsg); } catch { }
            LinksChanged?.Invoke();
        }
    }

    /// <summary>
    /// Drops every locally tracked guest link. Used after master-key rotation, where
    /// the relay has already invalidated all guest tokens server-side.
    /// </summary>
    public void ClearAllLocal()
    {
        _links.Clear();
        LinksChanged?.Invoke();
    }

    private void PruneExpired()
    {
        bool changed = false;
        var now = DateTime.UtcNow;
        foreach (var kvp in _links)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                if (_links.TryRemove(kvp.Key, out _)) changed = true;
            }
        }

        if (changed || !_links.IsEmpty)
        {
            LinksChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _relay.Connected -= OnRelayConnected;
        _timer.Stop();
        _links.Clear();
    }
}
