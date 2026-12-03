using System.Net.Http;
using Xunit;

namespace QuickDrop.Tests;

/// <summary>
/// A [Fact] that is skipped at discovery time unless a local wrangler dev server is
/// reachable. This avoids a green-but-empty integration test when the worker is offline.
/// </summary>
public sealed class WranglerFactAttribute : FactAttribute
{
    public const string BaseUrl = "http://127.0.0.1:8787";

    private static readonly Lazy<bool> Available = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public WranglerFactAttribute()
    {
        if (!Available.Value)
        {
            Skip = $"Local wrangler dev server is not running on {BaseUrl}.";
        }
    }

    private static bool Probe()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(750) };
            using var response = client
                .GetAsync($"{BaseUrl}/manifest.webmanifest")
                .GetAwaiter()
                .GetResult();
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
