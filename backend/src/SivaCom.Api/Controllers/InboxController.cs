using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SivaCom.Data.Services;

namespace SivaCom.Api.Controllers;

public sealed record InboxReplyRequest(string? Text);

/// <summary>The dashboard's WhatsApp Inbox. Signed-in operators only, like the rest of /api/admin.</summary>
[ApiController]
[Route("api/admin/inbox")]
[Authorize(Policy = AdminAuth.Policy)]
[RequireAdminHeader]
public sealed class InboxController(InboxService inbox) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 30, CancellationToken ct = default) =>
        Ok(await inbox.ListAsync(search, page, pageSize, ct));

    [HttpGet("unread")]
    public async Task<IActionResult> Unread(CancellationToken ct)
    {
        var (messages, chats) = await inbox.UnreadAsync(ct);
        return Ok(new { messages, chats });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Thread(Guid id, CancellationToken ct) =>
        await inbox.ThreadAsync(id, ct) is { } thread ? Ok(thread) : NotFound();

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> Read(Guid id, CancellationToken ct) =>
        await inbox.MarkReadAsync(id, ct) ? NoContent() : NotFound();

    [HttpPost("{id:guid}/reply")]
    public async Task<IActionResult> Reply(Guid id, InboxReplyRequest request, CancellationToken ct)
    {
        var result = await inbox.ReplyAsync(id, request.Text, User.Identity?.Name ?? "admin", ct);
        return result.Outcome switch
        {
            ReplyOutcome.Sent => Ok(result.Message),
            // The failed message is kept in the chat, marked failed, so the operator sees what happened.
            ReplyOutcome.Failed => StatusCode(StatusCodes.Status502BadGateway, new { message = result.Error, sent = result.Message }),
            ReplyOutcome.WindowClosed => Conflict(new { message = result.Error }),
            ReplyOutcome.NotFound => NotFound(),
            _ => BadRequest(new { message = result.Error }),
        };
    }
}
