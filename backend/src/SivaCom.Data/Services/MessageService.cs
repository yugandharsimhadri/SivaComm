using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SivaCom.Data.Security;

namespace SivaCom.Data.Services;

public sealed record MessageView(
    Guid MessageId,
    MessagePurpose Purpose,
    MessageStatus Status,
    DateTime CreatedAt,
    DateTime? SubmittedAt,
    DateTime? SentAt,
    DateTime? DeliveredAt,
    DateTime? ReadAt,
    DateTime? FailedAt);

/// <summary>Non-OTP messages (welcome today) and per-application status lookups.</summary>
public sealed class MessageService(
    IDbContextFactory<CommDbContext> factory,
    Crypto crypto,
    TimeProvider time,
    OutboxSignal outbox,
    IOptions<MessagingOptions> messagingOptions)
{
    private readonly MessagingOptions _messaging = messagingOptions.Value;

    /// <summary>
    /// Queues a welcome. Idempotent on <paramref name="clientReference"/>: a
    /// retried request gets the first message back rather than a second
    /// WhatsApp message.
    /// </summary>
    public Task<QueueMessageResult> QueueWelcomeAsync(
        CallerContext caller, string clientReference, string phone, IReadOnlyList<string> parameters, CancellationToken ct) =>
        QueueAsync(caller, MessagePurpose.Welcome, clientReference, phone, parameters, notify: true, ct);

    /// <summary>The most reminders one request may carry.</summary>
    public const int MaxBatch = 100;

    /// <summary>
    /// Queues a batch of reminders, each judged on its own: one bad number
    /// fails that item, not the batch. Each item is idempotent on its
    /// clientReference exactly as a welcome is, so a batch retried after a
    /// lost response sends nothing twice.
    /// </summary>
    /// <param name="purpose">Reminder or AppointmentReminder: the template every item goes on.</param>
    public async Task<(Outcome Outcome, string? Error, List<(string ClientReference, QueueMessageResult Result)> Items)> QueueRemindersAsync(
        CallerContext caller, IReadOnlyList<(string ClientReference, string Phone, IReadOnlyList<string> Parameters)> items, CancellationToken ct,
        MessagePurpose purpose = MessagePurpose.Reminder)
    {
        if (!MessagePurposes.IsReminder(purpose))
            return (Outcome.InvalidRequest, "purpose must be Reminder or AppointmentReminder.", []);

        if (items.Count is 0 or > MaxBatch)
            return (Outcome.InvalidRequest, $"Send 1–{MaxBatch} reminders per request.", []);

        if (items.Select(i => i.ClientReference).Distinct().Count() != items.Count)
            return (Outcome.InvalidRequest, "Each clientReference may appear once per request.", []);

        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            if (!await db.ApplicationTemplates.AnyAsync(t => t.ApplicationId == caller.ApplicationId && t.Purpose == purpose, ct))
                return (Outcome.InvalidRequest, purpose == MessagePurpose.Reminder
                    ? "No reminder template is configured for this application."
                    : "No appointment reminder template is configured for this application.", []);
        }

        var results = new List<(string, QueueMessageResult)>(items.Count);
        foreach (var i in items)
            results.Add((i.ClientReference ?? "", await QueueAsync(caller, purpose, i.ClientReference ?? "", i.Phone ?? "", i.Parameters ?? [], notify: false, ct)));

        if (results.Any(r => r.Item2.Outcome == Outcome.Queued)) outbox.Notify();
        return (Outcome.Queued, null, results);
    }

    /// <summary>The largest document a message may carry, decoded.</summary>
    public const int MaxDocumentBytes = 5 * 1024 * 1024;

    /// <summary>
    /// A general message on the application's <c>Common</c> template. Idempotent
    /// on clientReference like a welcome.
    /// </summary>
    public Task<QueueMessageResult> QueueCommonAsync(
        CallerContext caller, string clientReference, string phone, IReadOnlyList<string> parameters, CancellationToken ct) =>
        QueueAsync(caller, MessagePurpose.Common, clientReference, phone, parameters, notify: true, ct);

    /// <summary>
    /// A bill or a prescription: the application's template for that purpose,
    /// with the PDF as its document header. The PDF is kept encrypted only
    /// until WhatsApp has accepted the message, like every other payload.
    /// </summary>
    public Task<QueueMessageResult> QueueDocumentAsync(
        CallerContext caller, MessagePurpose purpose, string clientReference, string phone, IReadOnlyList<string> parameters,
        string fileName, string contentBase64, CancellationToken ct)
    {
        if (!MessagePurposes.CarriesDocument(purpose))
            return Task.FromResult(new QueueMessageResult(Outcome.InvalidRequest, Error: "purpose must be Bill or Prescription."));

        if (fileName is not { Length: >= 5 and <= 100 } || !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || fileName.IndexOfAny(['/', '\\', '\n', '\r', '"']) >= 0)
            return Task.FromResult(new QueueMessageResult(Outcome.InvalidRequest, Error: "fileName must be a .pdf name of at most 100 characters."));

        byte[] content;
        try { content = Convert.FromBase64String(contentBase64 ?? ""); }
        catch (FormatException) { return Task.FromResult(new QueueMessageResult(Outcome.InvalidRequest, Error: "contentBase64 is not base64.")); }

        if (content.Length is 0 or > MaxDocumentBytes)
            return Task.FromResult(new QueueMessageResult(Outcome.InvalidRequest, Error: "The document must be 1 byte to 5 MB."));
        if (!content.AsSpan().StartsWith("%PDF"u8))
            return Task.FromResult(new QueueMessageResult(Outcome.InvalidRequest, Error: "The document is not a PDF."));

        return QueueAsync(caller, purpose, clientReference, phone, parameters, notify: true, ct, (fileName, contentBase64!));
    }

    private async Task<QueueMessageResult> QueueAsync(
        CallerContext caller, MessagePurpose purpose, string clientReference, string phone, IReadOnlyList<string> parameters, bool notify,
        CancellationToken ct, (string Name, string Base64)? document = null)
    {
        var what = purpose.ToString().ToLowerInvariant();

        if (clientReference is not { Length: >= 8 and <= 100 })
            return new(Outcome.InvalidRequest, Error: "clientReference must be 8–100 characters.");

        if (parameters.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 200 || p.Contains('\n')))
            return new(Outcome.InvalidRequest, Error: "Each parameter must be 1–200 characters on one line.");

        if (!PhoneNumbers.TryNormalise(phone, _messaging.DefaultCountryCode, out var normalised))
            return new(Outcome.InvalidRequest, Error: "phone is not a number with a usable country code.");

        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(ct);

        var existing = await db.Messages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ApplicationId == caller.ApplicationId && m.ClientReference == clientReference, ct);
        if (existing is not null) return new(Outcome.Queued, existing.Id, existing.Status);

        var template = await db.ApplicationTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.ApplicationId == caller.ApplicationId && t.Purpose == purpose, ct);
        if (template is null)
            return new(Outcome.InvalidRequest, Error: $"No {what} template is configured for this application.");

        if (template.ParameterCount != parameters.Count)
            return new(Outcome.InvalidRequest, Error: $"The {what} template takes {template.ParameterCount} parameters.");

        var message = new Message
        {
            Id = Guid.CreateVersion7(),
            ApplicationId = caller.ApplicationId,
            Purpose = purpose,
            ClientReference = clientReference,
            TemplateName = template.TemplateName,
            LanguageCode = template.LanguageCode,
            RecipientEncrypted = crypto.Encrypt(normalised),
            RecipientMasked = PhoneNumbers.Mask(normalised),
            PayloadEncrypted = crypto.Encrypt(JsonSerializer.Serialize(
                new MessagePayload(parameters, template.Names(), document?.Name, document?.Base64))),
            Status = MessageStatus.Queued,
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Messages.Add(message);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Two concurrent retries of the same request: the unique index
            // let one in, and this one returns what that one queued.
            await using var fresh = await factory.CreateDbContextAsync(ct);
            var winner = await fresh.Messages.AsNoTracking()
                .FirstAsync(m => m.ApplicationId == caller.ApplicationId && m.ClientReference == clientReference, ct);
            return new(Outcome.Queued, winner.Id, winner.Status);
        }

        if (notify) outbox.Notify();
        return new(Outcome.Queued, message.Id, message.Status);
    }

    /// <summary>Only the caller's own messages; another application's id is
    /// simply not found.</summary>
    public async Task<MessageView?> GetAsync(CallerContext caller, Guid messageId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Messages.AsNoTracking()
            .Where(m => m.Id == messageId && m.ApplicationId == caller.ApplicationId)
            .Select(m => new MessageView(m.Id, m.Purpose, m.Status, m.CreatedAt, m.SubmittedAt, m.SentAt, m.DeliveredAt, m.ReadAt, m.FailedAt))
            .FirstOrDefaultAsync(ct);
    }
}
