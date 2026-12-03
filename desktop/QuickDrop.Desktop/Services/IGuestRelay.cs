namespace QuickDrop.Desktop.Services;

/// <summary>
/// Minimal relay surface needed by <see cref="GuestLinkService"/>. This keeps guest-link
/// creation testable without a live WebSocket connection.
/// </summary>
public interface IGuestRelay
{
    bool IsConnected { get; }

    event Action? Connected;

    Task SendJsonAsync<T>(T message, CancellationToken ct = default) where T : class;
}
