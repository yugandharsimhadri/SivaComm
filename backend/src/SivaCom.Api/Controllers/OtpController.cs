using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SivaCom.Api.Auth;
using SivaCom.Api.Contracts;
using SivaCom.Data.Services;

namespace SivaCom.Api.Controllers;

/// <summary>
/// OTP challenges for password reset. Callable only by a source
/// application's backend with a valid signature — never by a browser.
/// The verification result is returned synchronously here; it never depends
/// on, or waits for, WhatsApp delivery.
/// </summary>
[ApiController]
[Route("api/v1/otp/challenges")]
[Authorize(Policy = AppClaims.Policy)]
public sealed class OtpController(OtpService otp) : ControllerBase
{
    [HttpPost]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Create(CreateChallengeRequest request, CancellationToken ct)
    {
        if (request.Purpose is not (null or "PASSWORD_RESET"))
            return ApiStatus.Result(HttpContext, Outcome.InvalidRequest, message: "purpose must be PASSWORD_RESET.");

        var r = await otp.CreateAsync(HttpContext.Caller(), request.ResetReference, request.UserReference, request.Phone, ct);
        return Challenge(r, request.ResetReference);
    }

    [HttpPost("{challengeId:guid}/resend")]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Resend(Guid challengeId, ChallengeReferenceRequest request, CancellationToken ct)
    {
        var r = await otp.ResendAsync(HttpContext.Caller(), challengeId, request.ResetReference, ct);
        return Challenge(r, request.ResetReference);
    }

    [HttpPost("{challengeId:guid}/verify")]
    [EnableRateLimiting(RateLimits.Verify)]
    public async Task<IActionResult> Verify(Guid challengeId, VerifyOtpRequest request, CancellationToken ct)
    {
        var r = await otp.VerifyAsync(HttpContext.Caller(), challengeId, request.ResetReference, request.Otp ?? "", ct);

        return ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            ChallengeId = challengeId,
            ResetReference = r.Outcome == Outcome.Verified ? request.ResetReference : null,
            RemainingAttempts = r.RemainingAttempts,
            VerificationGrant = r.Outcome == Outcome.Verified ? r.Grant : null,
            ExpiresAtUtc = r.GrantExpiresAt,
            CorrelationId = b.CorrelationId,
        });
    }

    [HttpPost("{challengeId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid challengeId, ChallengeReferenceRequest request, CancellationToken ct)
    {
        var r = await otp.CancelAsync(HttpContext.Caller(), challengeId, request.ResetReference, ct);
        return ApiStatus.Result(HttpContext, r.Outcome, successOverride: Outcome.Cancelled);
    }

    /// <summary>The source backend reporting that it changed the password.
    /// Reporting only: SivaCom never changes, or even sees, a password.</summary>
    [HttpPost("{challengeId:guid}/completion")]
    public async Task<IActionResult> Completion(Guid challengeId, CompletionRequest request, CancellationToken ct)
    {
        if (request.Outcome != "PASSWORD_CHANGED")
            return ApiStatus.Result(HttpContext, Outcome.InvalidRequest, message: "outcome must be PASSWORD_CHANGED.");

        var r = await otp.CompleteAsync(HttpContext.Caller(), challengeId, request.ResetReference, ct);
        return ApiStatus.Result(HttpContext, r.Outcome, message: r.Error);
    }

    private IActionResult Challenge(CreateChallengeResult r, string resetReference) =>
        ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            ChallengeId = r.ChallengeId,
            ResetReference = r.ChallengeId is null ? null : resetReference,
            ExpiresAtUtc = r.ExpiresAt,
            ResendAvailableAtUtc = r.ResendAvailableAt,
            RetryAfterSeconds = b.RetryAfterSeconds,
            CorrelationId = b.CorrelationId,
        }, message: r.Error, retryAfter: r.RetryAfter);
}

[ApiController]
[Route("api/v1/grants")]
[Authorize(Policy = AppClaims.Policy)]
public sealed class GrantsController(OtpService otp) : ControllerBase
{
    /// <summary>
    /// Spends a verification grant. Idempotency-Key is required: the source
    /// application uses its own reset transaction id, so a retry after a lost
    /// response succeeds again instead of looking like a replay.
    /// </summary>
    [HttpPost("consume")]
    [EnableRateLimiting(RateLimits.Verify)]
    public async Task<IActionResult> Consume(
        ConsumeGrantRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        if (idempotencyKey is not { Length: >= 8 and <= 100 })
            return ApiStatus.Result(HttpContext, Outcome.InvalidRequest, message: "An Idempotency-Key header of 8–100 characters is required.");

        var r = await otp.ConsumeAsync(HttpContext.Caller(), request.Grant, request.ResetReference, idempotencyKey, ct);

        return ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            ChallengeId = r.ChallengeId,
            ResetReference = r.ResetReference,
            UserReference = r.UserReference,
            Replayed = r.Outcome == Outcome.Consumed ? r.Replayed : null,
            CorrelationId = b.CorrelationId,
        });
    }
}

[ApiController]
[Route("api/v1/messages")]
[Authorize(Policy = AppClaims.Policy)]
public sealed class MessagesController(MessageService messages, ILogger<MessagesController> logger) : ControllerBase
{
    [HttpPost("welcome")]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Welcome(WelcomeRequest request, CancellationToken ct)
    {
        var r = await messages.QueueWelcomeAsync(HttpContext.Caller(), request.ClientReference, request.Phone, request.Parameters ?? [], ct);
        return ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            MessageId = r.MessageId,
            CorrelationId = b.CorrelationId,
        }, message: r.Error);
    }

    /// <summary>A general message on the Common template. Idempotent on clientReference.</summary>
    [HttpPost("common")]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Common(CommonRequest request, CancellationToken ct)
    {
        var r = await messages.QueueCommonAsync(HttpContext.Caller(), request.ClientReference, request.Phone, request.Parameters ?? [], ct);
        return Queued(r);
    }

    /// <summary>
    /// A bill or prescription with its PDF in the template's document header.
    /// The body may be up to about 7 MB (a 5 MB PDF as base64); see AppSignatureHandler.
    /// </summary>
    [HttpPost("documents")]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Documents(DocumentRequest request, CancellationToken ct)
    {
        if (!Enum.TryParse<SivaCom.Data.MessagePurpose>(request.Purpose, ignoreCase: true, out var purpose)
            || !SivaCom.Data.MessagePurposes.CarriesDocument(purpose))
            return ApiStatus.Result(HttpContext, Outcome.InvalidRequest, message: "purpose must be Bill or Prescription.");

        var r = await messages.QueueDocumentAsync(HttpContext.Caller(), purpose, request.ClientReference, request.Phone,
            request.Parameters ?? [], request.FileName, request.ContentBase64, ct);

        // The request line that follows names the message id; this one names the PDF it carries.
        logger.LogInformation("{Application:l} {Purpose} {ClientReference:l}: PDF {FileName:l} ({Kb} KB) -> {Status:l}{MessageId:l}{Error:l}",
            HttpContext.Caller().ApplicationCode, purpose, request.ClientReference, request.FileName,
            (request.ContentBase64?.Length ?? 0) * 3 / 4 / 1024, ApiStatus.Name(r.Outcome),
            r.MessageId is { } id ? $" message {id}" : "", r.Error is null ? "" : $" - {r.Error}");
        return Queued(r);
    }

    private IActionResult Queued(QueueMessageResult r) =>
        ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            MessageId = r.MessageId,
            CorrelationId = b.CorrelationId,
        }, message: r.Error);

    /// <summary>
    /// Up to 100 reminders in one call, counted once against the rate limit.
    /// 202 when the batch was accepted, whatever happened to each item: the
    /// caller reads Results for that.
    /// </summary>
    [HttpPost("reminders")]
    [EnableRateLimiting(RateLimits.Create)]
    public async Task<IActionResult> Reminders(RemindersRequest request, CancellationToken ct)
    {
        var purpose = SivaCom.Data.MessagePurpose.Reminder;
        if (!string.IsNullOrWhiteSpace(request.Purpose)
            && (!Enum.TryParse(request.Purpose, ignoreCase: true, out purpose) || !SivaCom.Data.MessagePurposes.IsReminder(purpose)))
            return ApiStatus.Result(HttpContext, Outcome.InvalidRequest, message: "purpose must be Reminder or AppointmentReminder.");

        var items = (request.Items ?? []).Select(i => (i.ClientReference, i.Phone, i.Parameters ?? (IReadOnlyList<string>)[])).ToList();
        var r = await messages.QueueRemindersAsync(HttpContext.Caller(), items, ct, purpose);

        // One line per reminder: the batch's own request line cannot say which
        // ones were queued and which refused. Follow a message id further in the
        // outbox lines ("Sending message ...", "accepted ...") and the webhook's.
        var app = HttpContext.Caller().ApplicationCode;
        foreach (var (reference, result) in r.Items)
        {
            if (result.Outcome == Outcome.Queued)
                logger.LogInformation("{Application:l} {Purpose} {ClientReference:l} -> QUEUED message {MessageId}", app, purpose, reference, result.MessageId);
            else
                logger.LogWarning("{Application:l} {Purpose} {ClientReference:l} -> {Status:l} - {Error:l}", app, purpose, reference, ApiStatus.Name(result.Outcome), result.Error);
        }

        return ApiStatus.Result(HttpContext, r.Outcome, b => new ApiResponse
        {
            Success = b.Success,
            Status = b.Status,
            Message = b.Message,
            Results = r.Items.Select(i => new BatchItemResponse(
                i.ClientReference,
                i.Result.Outcome == Outcome.Queued,
                ApiStatus.Name(i.Result.Outcome),
                i.Result.MessageId,
                i.Result.Error)).ToList(),
            CorrelationId = b.CorrelationId,
        }, message: r.Error);
    }

    /// <summary>Delivery status of one of the caller's own messages.</summary>
    [HttpGet("{messageId:guid}")]
    public async Task<IActionResult> Get(Guid messageId, CancellationToken ct)
    {
        var m = await messages.GetAsync(HttpContext.Caller(), messageId, ct);
        if (m is null) return NotFound(new { success = false, status = "MESSAGE_NOT_FOUND", correlationId = HttpContext.CorrelationId() });

        return Ok(new { success = true, status = m.Status.ToString().ToUpperInvariant(), message = m, correlationId = HttpContext.CorrelationId() });
    }
}
