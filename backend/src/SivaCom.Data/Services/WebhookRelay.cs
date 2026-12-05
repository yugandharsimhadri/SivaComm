using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SivaCom.Data.Services;

/// <summary>
/// Meta sends a WhatsApp number's webhooks to ONE address — SivaCom. Other
/// systems that need them too (the Chatwoot team inbox, for two-way chat)
/// get an exact copy: the same raw body and Meta's X-Hub-Signature-256, so
/// to them it looks as if Meta called them directly.
/// </summary>
public sealed class WebhookRelayOptions
{
    public const string SectionName = "WebhookRelay";

    /// <summary>Full URLs, e.g. https://chat.sivayaantechnologies.com/webhooks/whatsapp/+916304938912. Empty = no copies.</summary>
    public List<string> Urls { get; set; } = [];

    public int TimeoutSeconds { get; set; } = 10;
}

public sealed class WebhookRelay(HttpClient http, IOptions<WebhookRelayOptions> options, ILogger<WebhookRelay> logger)
{
    // A retried webhook is not copied again to a target that already took it.
    private static readonly ConcurrentDictionary<string, DateTime> Delivered = new();
    private static readonly TimeSpan Remember = TimeSpan.FromHours(24);

    /// <returns>False when a target was temporarily unreachable (5xx, timeout), so Meta should retry.
    /// A target that refuses the copy (4xx) is a configuration error: logged, not retried.</returns>
    public async Task<bool> RelayAsync(byte[] body, string? signature, CancellationToken ct)
    {
        var o = options.Value;
        var urls = o.Urls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        if (urls.Count == 0) return true;

        Prune();
        var hash = Convert.ToHexString(SHA256.HashData(body));
        var allOk = true;

        foreach (var url in urls)
        {
            var key = hash + "|" + url;
            if (Delivered.ContainsKey(key)) continue;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new("application/json");
                if (!string.IsNullOrEmpty(signature)) request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", signature);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(o.TimeoutSeconds, 1, 60)));
                using var response = await http.SendAsync(request, cts.Token);

                if (response.IsSuccessStatusCode)
                {
                    Delivered[key] = DateTime.UtcNow;
                    logger.LogDebug("WhatsApp webhook copied to {Url:l}.", url);
                }
                else if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    allOk = false;
                    logger.LogWarning("WhatsApp webhook copy to {Url:l} failed: {Status}. Meta will retry.", url, (int)response.StatusCode);
                }
                else
                {
                    Delivered[key] = DateTime.UtcNow; // retrying cannot fix a 4xx
                    logger.LogError("WhatsApp webhook copy to {Url:l} REFUSED: {Status}{Hint:l}. Not retried — fix WebhookRelay:Urls.",
                        url, (int)response.StatusCode,
                        response.StatusCode == HttpStatusCode.NotFound ? " (for Chatwoot: the URL must end in the inbox's phone number, e.g. /webhooks/whatsapp/+916304938912)" : "");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                allOk = false;
                logger.LogWarning("WhatsApp webhook copy to {Url:l} failed: {Error:l}. Meta will retry.", url, ex.Message);
            }
        }
        return allOk;
    }

    private static void Prune()
    {
        var cutoff = DateTime.UtcNow - Remember;
        foreach (var (k, at) in Delivered)
            if (at < cutoff) Delivered.TryRemove(k, out _);
    }
}
