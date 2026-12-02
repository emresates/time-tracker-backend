using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace LifeTracker.IntegrationTests;

/// <summary>Stub of the RevenueCat subscribers endpoint: answers the JSON set for a user, 500 otherwise.</summary>
public sealed class TestRevenueCat : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, string> subscribers = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentQueue<string> Requests { get; } = new();

    public void Set(Guid user, DateTimeOffset? expires, string product, bool unsubscribed = false) => subscribers[user.ToString()] =
        JsonSerializer.Serialize(new
        {
            subscriber = new
            {
                entitlements = new Dictionary<string, object>
                {
                    ["premium"] = new { expires_date = expires?.ToString("O"), product_identifier = product }
                },
                subscriptions = new Dictionary<string, object>
                {
                    [product] = new { expires_date = expires?.ToString("O"), unsubscribe_detected_at = unsubscribed ? "2026-01-01T00:00:00Z" : null }
                }
            }
        });

    public void SetNone(Guid user) => subscribers[user.ToString()] = "{ \"subscriber\": { \"entitlements\": {}, \"subscriptions\": {} } }";

    public void Remove(Guid user) => subscribers.TryRemove(user.ToString(), out _);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Enqueue($"{request.Headers.Authorization} {request.RequestUri}");
        var user = request.RequestUri!.Segments[^1];
        return Task.FromResult(subscribers.TryGetValue(user, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }

    protected override void Dispose(bool disposing)
    {
        // Shared by every handler pipeline the client factory builds; never disposed with one of them.
    }
}
