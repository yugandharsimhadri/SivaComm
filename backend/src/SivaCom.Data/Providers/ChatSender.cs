using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SivaCom.Data.Providers;

/// <summary>A free-text reply from the WhatsApp Inbox: Meta's message id, or why it was not sent.</summary>
public sealed record ChatSendResult(string? ProviderMessageId, string? Error)
{
    public bool Sent => ProviderMessageId is not null;
}

/// <summary>Sends the Inbox's free-text replies. Only valid inside the 24-hour
/// customer-service window; the Inbox checks that before calling.</summary>
public interface IChatSender
{
    Task<ChatSendResult> SendTextAsync(string to, string text, CancellationToken ct);
}

public sealed class WhatsAppChatSender(HttpClient http, IOptions<WhatsAppOptions> options, ILogger<WhatsAppChatSender> logger) : IChatSender
{
    public async Task<ChatSendResult> SendTextAsync(string to, string text, CancellationToken ct)
    {
        var o = options.Value;
        var url = $"https://graph.facebook.com/{o.ApiVersion}/{o.PhoneNumberId}/messages";
        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to,
            type = "text",
            text = new { preview_url = false, body = text },
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
            request.Headers.Authorization = new("Bearer", o.AccessToken);
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (response.IsSuccessStatusCode &&
                doc.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0 &&
                messages[0].TryGetProperty("id", out var id))
                return new ChatSendResult(id.GetString(), null);

            var error = "WhatsApp " + (int)response.StatusCode;
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) ? c.ToString() : "?";
                var msg = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                error += $" (#{code}) {msg}";
            }
            if (error.Length > 200) error = error[..200];
            logger.LogWarning("Inbox reply refused: {Error:l}", error);
            return new ChatSendResult(null, error);
        }
        catch (JsonException)
        {
            return new ChatSendResult(null, "WhatsApp returned an unreadable answer");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Inbox reply could not reach WhatsApp: {Error:l}", ex.Message);
            return new ChatSendResult(null, ex is TaskCanceledException ? "timeout reaching WhatsApp" : "network error: " + ex.Message);
        }
    }
}

/// <summary>Stands in when the WhatsApp section is empty: nothing is sent, and the Inbox shows why.</summary>
public sealed class NotConfiguredChatSender : IChatSender
{
    public Task<ChatSendResult> SendTextAsync(string to, string text, CancellationToken ct) =>
        Task.FromResult(new ChatSendResult(null, "Not sent: WhatsApp is not configured (AccessToken / PhoneNumberId empty)."));
}
