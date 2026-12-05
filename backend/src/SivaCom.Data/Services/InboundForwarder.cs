using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SivaCom.Data.Services;

/// <summary>A message someone sent to our WhatsApp number (not a delivery receipt).</summary>
public sealed record InboundMessage(string MessageId, string From, string? Name, string Text, DateTime SentAt, string Kind = "text");

/// <summary>
/// Where incoming WhatsApp messages go. SivaCom owns the one Meta webhook, so
/// it hands every message people send us to the application that acts on them
/// — today the Sivayaan CRM's <c>POST /api/whatsapp/inbound</c>, which matches
/// "Ref: L123" from a field-visit QR code to its lead.
/// </summary>
public sealed class InboundForwardOptions
{
    public const string SectionName = "InboundForward";

    /// <summary>Full URL, e.g. https://crmapi.sivayaantechnologies.com/api/whatsapp/inbound. Empty = incoming messages are dropped (logged).</summary>
    public string Url { get; set; } = "";

    /// <summary>Sent as X-Api-Key; the same value as the CRM's WhatsApp:InboundKey.</summary>
    public string ApiKey { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 10;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

public sealed class InboundForwarder(HttpClient http, IOptions<InboundForwardOptions> options, ILogger<InboundForwarder> logger)
{
    // Meta redelivers a webhook it is unsure we received; a message already
    // handed over is not handed over again. Kept a day, in memory: a restart
    // forgets it, and the CRM treats a repeated "Ref:" message as harmless.
    private static readonly ConcurrentDictionary<string, DateTime> Forwarded = new();
    private static readonly TimeSpan Remember = TimeSpan.FromHours(24);

    /// <returns>False when at least one message could not be handed over, so Meta should retry the webhook.</returns>
    public async Task<bool> ForwardAllAsync(IReadOnlyList<InboundMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0) return true;

        var o = options.Value;
        if (!o.IsConfigured)
        {
            // Not an error Meta can fix by retrying: answer 200 and say so loudly.
            logger.LogWarning("WhatsApp: {Count} incoming message(s) received but NOT forwarded: InboundForward:Url or InboundForward:ApiKey is empty. " +
                              "Set them so the CRM receives QR scans and replies.", messages.Count);
            return true;
        }

        Prune();
        var allOk = true;
        foreach (var m in messages)
        {
            if (Forwarded.ContainsKey(m.MessageId))
            {
                logger.LogDebug("Incoming WhatsApp message {MessageId:l} already forwarded; duplicate ignored.", m.MessageId);
                continue;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, o.Url)
                {
                    Content = JsonContent.Create(new { from = "+" + m.From, text = m.Text, name = m.Name }),
                };
                request.Headers.Add("X-Api-Key", o.ApiKey);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(o.TimeoutSeconds, 1, 60)));
                using var response = await http.SendAsync(request, cts.Token);

                if (response.IsSuccessStatusCode)
                {
                    Forwarded[m.MessageId] = DateTime.UtcNow;
                    var action = await ReadActionAsync(response, cts.Token);
                    logger.LogInformation("Incoming WhatsApp message {MessageId:l} forwarded: {Action:l}.", m.MessageId, action);
                }
                else
                {
                    allOk = false;
                    logger.LogWarning("Incoming WhatsApp message {MessageId:l} NOT forwarded: the receiver answered {Status} {Reason:l}{Hint:l}. Meta will retry.",
                        m.MessageId, (int)response.StatusCode, response.ReasonPhrase ?? "",
                        response.StatusCode switch
                        {
                            System.Net.HttpStatusCode.Unauthorized => " (InboundForward:ApiKey does not match the CRM's WhatsApp:InboundKey)",
                            System.Net.HttpStatusCode.NotFound => " (wrong URL, or the CRM's WhatsApp:InboundKey is empty, which switches the endpoint off)",
                            _ => "",
                        });
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                allOk = false;
                logger.LogWarning("Incoming WhatsApp message {MessageId:l} NOT forwarded: {Error:l}. Meta will retry.", m.MessageId, ex.Message);
            }
        }
        return allOk;
    }

    private static async Task<string> ReadActionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("matched", out var matched) && matched.ValueKind == JsonValueKind.False)
                return "no matching lead";
            var lead = root.TryGetProperty("leadId", out var l) ? l.ToString() : "?";
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            var created = root.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.True;
            return $"lead {lead}{(created ? " (new)" : "")}, {action ?? "logged"}";
        }
        catch (JsonException) { return "accepted"; }
    }

    private static void Prune()
    {
        var cutoff = DateTime.UtcNow - Remember;
        foreach (var (id, at) in Forwarded)
            if (at < cutoff) Forwarded.TryRemove(id, out _);
    }
}
