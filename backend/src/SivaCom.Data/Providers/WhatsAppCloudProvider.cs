using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SivaCom.Data.Providers;

public sealed class WhatsAppOptions
{
    public const string SectionName = "WhatsApp";

    /// <summary>Permanent System User token. Never the 24-hour dashboard token.</summary>
    public string AccessToken { get; set; } = "";

    /// <summary>The phone number <b>id</b> from API Setup, not the number.</summary>
    public string PhoneNumberId { get; set; } = "";

    /// <summary>The Meta app secret, used to check X-Hub-Signature-256 on webhooks.</summary>
    public string AppSecret { get; set; } = "";

    /// <summary>Chosen by us and typed into Meta's webhook setup; echoed back on the verify GET.</summary>
    public string WebhookVerifyToken { get; set; } = "";

    public string ApiVersion { get; set; } = "v21.0";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AccessToken) && !string.IsNullOrWhiteSpace(PhoneNumberId);
}

/// <summary>
/// Meta's WhatsApp Cloud API. Ported from HMS_WEB's WhatsAppCloudMessageSender
/// with three changes: it returns Meta's message id (the key every delivery
/// webhook reports against), it classifies failures so the worker knows
/// whether a retry can help, and it never logs a response body, which can
/// echo the recipient back.
///
/// An OTP goes out as an <b>Authentication</b> template: the code is the one
/// body parameter, and the same code fills the copy-code button. Meta requires
/// that category for one-time codes.
/// </summary>
public sealed class WhatsAppCloudProvider(
    HttpClient http,
    IOptions<WhatsAppOptions> options,
    ILogger<WhatsAppCloudProvider> logger) : IMessageProvider
{
    private readonly WhatsAppOptions _options = options.Value;

    public string Name => "whatsapp-cloud";
    public MessageChannel Channel => MessageChannel.WhatsApp;

    /// <summary>
    /// Positional ({{1}}, {{2}}) unless the template was approved with named
    /// parameters ({{name}}): Meta then wants each value with its name, and
    /// rejects the message without them.
    /// </summary>
    public static object[] BodyParameters(ProviderMessage message) =>
        message.ParameterNames is { } names && names.Count == message.Parameters.Count
            ? message.Parameters.Select((p, i) => (object)new { type = "text", parameter_name = names[i], text = p }).ToArray()
            : message.Parameters.Select(p => (object)new { type = "text", text = p }).ToArray();

    public async Task<ProviderResult> SendAsync(ProviderMessage message, CancellationToken ct)
    {
        var components = new List<object>();

        // A bill or prescription: the PDF goes to WhatsApp's own media store
        // first and the template's document header names it by id. Never a
        // link - that would put a patient's document on a public URL.
        if (message.Document is { } document)
        {
            var (mediaId, failure) = await UploadAsync(message.MessageId, document, ct);
            if (failure is not null) return failure;
            components.Add(new
            {
                type = "header",
                parameters = new object[] { new { type = "document", document = new { id = mediaId, filename = document.FileName } } },
            });
        }

        components.Add(new
        {
            type = "body",
            parameters = BodyParameters(message),
        });

        if (message.Purpose == MessagePurpose.PasswordResetOtp)
        {
            components.Add(new
            {
                type = "button",
                sub_type = "url",
                index = "0",
                parameters = new[] { new { type = "text", text = message.Parameters[0] } },
            });
        }

        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = message.To,
            type = "template",
            template = new
            {
                name = message.TemplateName,
                language = new { code = message.LanguageCode },
                components,
            },
        };

        var url = $"https://graph.facebook.com/{_options.ApiVersion}/{_options.PhoneNumberId}/messages";

        HttpResponseMessage response;
        string body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
            request.Headers.Authorization = new("Bearer", _options.AccessToken);

            response = await http.SendAsync(request, ct);
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // The socket or DNS error is what tells an operator why ("No such
            // host is known", "connection refused", a proxy); it names hosts,
            // never the recipient.
            var reason = ex is TaskCanceledException ? "timeout" : $"network error: {ex.Message}";
            logger.LogDebug("Could not reach WhatsApp for message {MessageId}: {Error}", message.MessageId, reason);
            return ProviderResult.Transient(reason);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                var id = ReadMessageId(body);
                if (id is null)
                {
                    logger.LogError("WhatsApp accepted message {MessageId} but returned no message id.", message.MessageId);
                    return ProviderResult.Permanent("accepted without a message id");
                }

                // The outbox logs the outcome of every attempt (OutboxProcessor).
                logger.LogDebug("WhatsApp accepted message {MessageId} as {ProviderId}.", message.MessageId, id);
                return ProviderResult.Accepted(id);
            }

            var error = ReadError(body);
            var summary = $"WhatsApp {(int)response.StatusCode} {error}";
            logger.LogDebug("WhatsApp refused message {MessageId}: {Error}", message.MessageId, summary);

            // 429 and 5xx can succeed on a later attempt. Everything else —
            // a missing template, an expired token, an unknown number — will
            // fail identically, so retrying only delays the failure report.
            return response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                ? ProviderResult.Transient(summary)
                : ProviderResult.Permanent(summary);
        }
    }

    /// <summary>POST /{phone-number-id}/media; the id it returns is good for 30 days.</summary>
    private async Task<(string? MediaId, ProviderResult? Failure)> UploadAsync(Guid messageId, ProviderDocument document, CancellationToken ct)
    {
        var url = $"https://graph.facebook.com/{_options.ApiVersion}/{_options.PhoneNumberId}/media";
        try
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("whatsapp"), "messaging_product" },
                { new StringContent("application/pdf"), "type" },
            };
            var file = new ByteArrayContent(document.Content);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", document.FileName);

            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            request.Headers.Authorization = new("Bearer", _options.AccessToken);
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode)
            {
                string? id = null;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    id = doc.RootElement.TryGetProperty("id", out var v) ? v.GetString() : null;
                }
                catch (JsonException) { }
                return id is null
                    ? (null, ProviderResult.Permanent("document upload accepted without a media id"))
                    : (id, null);
            }

            var summary = $"WhatsApp document upload {(int)response.StatusCode} {ReadError(body)}";
            logger.LogDebug("WhatsApp refused the document for message {MessageId}: {Error}", messageId, summary);
            return (null, response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                ? ProviderResult.Transient(summary)
                : ProviderResult.Permanent(summary));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            var reason = ex is TaskCanceledException ? "timeout uploading the document" : $"network error uploading the document: {ex.Message}";
            return (null, ProviderResult.Transient(reason));
        }
    }

    private static string? ReadMessageId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0
                ? messages[0].GetProperty("id").GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>"(#132001) Template name does not exist" — code and title,
    /// which is what an operator needs and contains no personal data.</summary>
    private static string ReadError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) ? c.ToString() : "?";
                var msg = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                var text = $"(#{code}) {msg ?? "error"}";
                return text.Length <= 200 ? text : text[..200];
            }
        }
        catch (JsonException) { }

        return "unreadable error response";
    }
}
