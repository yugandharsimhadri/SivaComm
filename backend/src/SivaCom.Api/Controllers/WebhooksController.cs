using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SivaCom.Data.Providers;
using SivaCom.Data.Services;

namespace SivaCom.Api.Controllers;

/// <summary>
/// Meta's webhook: delivery receipts, and the messages people send us, which
/// are handed to the CRM (<see cref="InboundForwarder"/>); an exact copy also
/// goes to the Chatwoot inbox (<see cref="WebhookRelay"/>). Anonymous at the HTTP level and authenticated by
/// Meta's own signature over the raw body, checked before anything is parsed.
/// </summary>
[ApiController]
[Route("api/v1/webhooks/whatsapp")]
[AllowAnonymous]
public sealed class WebhooksController(
    WebhookService webhooks,
    InboundForwarder forwarder,
    WebhookRelay relay,
    InboxService inbox,
    IOptions<WhatsAppOptions> options,
    ILogger<WebhooksController> logger) : ControllerBase
{
    /// <summary>Meta's one-time subscription handshake.</summary>
    [HttpGet]
    public IActionResult Verify(
        [FromQuery(Name = "hub.mode")] string? mode,
        [FromQuery(Name = "hub.verify_token")] string? token,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        var expected = options.Value.WebhookVerifyToken;
        if (mode == "subscribe" && !string.IsNullOrEmpty(expected) && token is not null &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected)))
        {
            logger.LogInformation("Meta webhook verification succeeded: Meta will now send delivery statuses here.");
            return Content(challenge ?? "", "text/plain");
        }

        logger.LogWarning("Meta webhook verification refused: {Reason:l}.",
            string.IsNullOrEmpty(expected) ? "WhatsApp:WebhookVerifyToken is empty in the config"
            : mode != "subscribe" ? $"hub.mode was '{mode}', not 'subscribe'"
            : "the verify token typed into Meta does not match WhatsApp:WebhookVerifyToken");
        return StatusCode(StatusCodes.Status403Forbidden);
    }

    [HttpPost]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();

        if (!WebhookService.SignatureIsValid(body, Request.Headers["X-Hub-Signature-256"], options.Value.AppSecret))
        {
            logger.LogWarning("WhatsApp webhook rejected: {Reason:l}. Delivery statuses are not being recorded.",
                string.IsNullOrEmpty(options.Value.AppSecret) ? "WhatsApp:AppSecret is empty in the config"
                : "its signature does not match WhatsApp:AppSecret (wrong app secret, or it was reset in Meta)");
            return Unauthorized();
        }

        List<StatusUpdate> updates;
        List<InboundMessage> inbound;
        try
        {
            updates = WebhookService.Parse(body);
            inbound = WebhookService.ParseInbound(body);
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest();
        }

        await webhooks.ApplyAsync(updates, ct);

        // The WhatsApp Inbox in the dashboard: incoming messages, and ticks
        // for replies sent from it. A database error here is a 500, so Meta
        // re-delivers; both steps skip what they already recorded.
        await inbox.RecordInboundAsync(inbound, ct);
        await inbox.ApplyStatusesAsync(updates, ct);

        // A message the CRM or the inbox could not take is answered 503 so
        // Meta delivers the webhook again. Every step skips what it already
        // handled, so a retry only redoes what failed.
        var forwardedOk = await forwarder.ForwardAllAsync(inbound, ct);
        var relayedOk = await relay.RelayAsync(body, Request.Headers["X-Hub-Signature-256"], ct);
        if (!forwardedOk || !relayedOk)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        // 200 promptly, including for duplicates: anything else makes Meta
        // retry, and the retries are what duplicates are.
        return Ok();
    }
}
