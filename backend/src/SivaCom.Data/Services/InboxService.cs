using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using SivaCom.Data.Providers;
using SivaCom.Data.Security;

namespace SivaCom.Data.Services;

public sealed record ChatContactView(
    Guid Id, string? Name, string Phone, int Unread, DateTime LastMessageAt, DateTime? LastInboundAt,
    bool WindowOpen, DateTime? WindowClosesAt, string? Preview, string? PreviewDirection);

public sealed record ChatMessageView(Guid Id, string Direction, string Kind, string Text, string Status, string? Error, string? SentBy, DateTime At);

public sealed record ChatThread(ChatContactView Contact, List<ChatMessageView> Messages);

public sealed record ChatPage(List<ChatContactView> Items, int Total, int PageNumber, int PageSize);

public enum ReplyOutcome { Sent, Failed, WindowClosed, NotFound, Invalid }

public sealed record ReplyResult(ReplyOutcome Outcome, ChatMessageView? Message, string? Error);

/// <summary>
/// The WhatsApp Inbox: every message people send to our number, and the
/// replies typed in the dashboard. Numbers and text are encrypted at rest
/// like the rest of SivaCom; a contact is found by the keyed HMAC of its
/// number. Plain SQL on purpose (see the WhatsAppInbox migration).
/// Ties on <c>at</c> (Meta's timestamps are whole seconds) are broken by
/// <c>seq</c>, the order the messages reached us.
///
/// WhatsApp's rule: a free-text reply is only allowed within 24 hours of the
/// customer's last message. After that only an approved template can be sent.
/// </summary>
public sealed class InboxService(
    IDbContextFactory<CommDbContext> factory,
    Crypto crypto,
    TimeProvider time,
    IChatSender sender,
    IOptions<InboxOptions> options,
    ILogger<InboxService> logger)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);
    public const int MaxReplyLength = 4096;

    // ── From the webhook ────────────────────────────────────────────────────

    /// <returns>How many messages were new (Meta's re-deliveries are skipped).</returns>
    public async Task<int> RecordInboundAsync(IReadOnlyList<InboundMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0) return 0;
        var now = Now();
        var added = 0;

        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        foreach (var m in messages)
        {
            await using var tx = await conn.BeginTransactionAsync(ct);

            var contactId = (Guid)(await Cmd(conn, tx, """
                INSERT INTO comm.chat_contacts (id, wa_id_hmac, wa_id_encrypted, name, unread, last_message_at, last_inbound_at, created_at)
                VALUES (@id, @hmac, @enc, @name, 0, @at, @at, @now)
                ON CONFLICT (wa_id_hmac) DO UPDATE SET name = COALESCE(EXCLUDED.name, comm.chat_contacts.name)
                RETURNING id
                """,
                ("id", Guid.CreateVersion7()), ("hmac", crypto.LookupHmac(m.From)), ("enc", crypto.Encrypt(m.From)),
                ("name", Trim(m.Name, 120)), ("at", m.SentAt), ("now", now)).ExecuteScalarAsync(ct))!;

            var inserted = await Cmd(conn, tx, """
                INSERT INTO comm.chat_messages (id, contact_id, direction, provider_message_id, kind, body_encrypted, status, at)
                VALUES (@id, @contact, 'in', @wamid, @kind, @body, 'received', @at)
                ON CONFLICT (provider_message_id) WHERE provider_message_id IS NOT NULL DO NOTHING
                """,
                ("id", Guid.CreateVersion7()), ("contact", contactId), ("wamid", m.MessageId),
                ("kind", Trim(m.Kind, 24) ?? "text"), ("body", crypto.Encrypt(m.Text)), ("at", m.SentAt)).ExecuteNonQueryAsync(ct);

            if (inserted == 1)
            {
                await Cmd(conn, tx, """
                    UPDATE comm.chat_contacts SET unread = unread + 1,
                        last_message_at = GREATEST(last_message_at, @at),
                        last_inbound_at = GREATEST(COALESCE(last_inbound_at, @at), @at)
                    WHERE id = @contact
                    """, ("contact", contactId), ("at", m.SentAt)).ExecuteNonQueryAsync(ct);
                added++;
            }
            await tx.CommitAsync(ct);
        }

        if (added > 0) logger.LogInformation("WhatsApp Inbox: {Count} new incoming message(s).", added);
        return added;
    }

    /// <summary>Delivery ticks for replies sent from the Inbox. Only ever moves forward.</summary>
    public async Task ApplyStatusesAsync(IReadOnlyList<StatusUpdate> updates, CancellationToken ct)
    {
        if (updates.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        foreach (var u in updates)
        {
            var status = u.Status.ToString().ToLowerInvariant();
            await Cmd(conn, null, """
                UPDATE comm.chat_messages
                SET status = @status, error = COALESCE(@error, error)
                WHERE provider_message_id = @wamid AND direction = 'out'
                  AND (CASE status WHEN 'sending' THEN 0 WHEN 'sent' THEN 1 WHEN 'delivered' THEN 2 WHEN 'read' THEN 3 ELSE 4 END)
                    < (CASE @status WHEN 'sending' THEN 0 WHEN 'sent' THEN 1 WHEN 'delivered' THEN 2 WHEN 'read' THEN 3 ELSE 4 END)
                """,
                ("status", status), ("error", u.ErrorCode is null ? null : "WhatsApp error " + u.ErrorCode), ("wamid", u.ProviderMessageId))
                .ExecuteNonQueryAsync(ct);
        }
    }

    // ── For the dashboard ───────────────────────────────────────────────────

    public async Task<ChatPage> ListAsync(string? search, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var where = "";
        var args = new List<(string Name, object? Value)>();
        var term = (search ?? "").Trim();
        var digits = new string(term.Where(char.IsDigit).ToArray());
        if (digits.Length >= 10)
        {
            if (digits.Length == 10) digits = "91" + digits;
            where = "WHERE c.wa_id_hmac = @hmac";
            args.Add(("hmac", crypto.LookupHmac(digits)));
        }
        else if (term.Length > 0)
        {
            where = "WHERE c.name ILIKE @name";
            args.Add(("name", "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        var total = Convert.ToInt32(await Cmd(conn, null, $"SELECT COUNT(*) FROM comm.chat_contacts c {where}", [.. args]).ExecuteScalarAsync(ct));

        var items = new List<ChatContactView>();
        await using (var reader = await Cmd(conn, null, $"""
            SELECT c.id, c.name, c.wa_id_encrypted, c.unread, c.last_message_at, c.last_inbound_at, m.direction, m.body_encrypted
            FROM comm.chat_contacts c
            LEFT JOIN LATERAL (SELECT direction, body_encrypted FROM comm.chat_messages WHERE contact_id = c.id ORDER BY at DESC, seq DESC LIMIT 1) m ON true
            {where}
            ORDER BY c.last_message_at DESC
            LIMIT @take OFFSET @skip
            """, [.. args, ("take", pageSize), ("skip", (page - 1) * pageSize)]).ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) items.Add(ReadContact(reader));
        }

        return new ChatPage(items, total, page, pageSize);
    }

    public async Task<ChatThread?> ThreadAsync(Guid contactId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        ChatContactView? contact = null;
        await using (var reader = await Cmd(conn, null, """
            SELECT c.id, c.name, c.wa_id_encrypted, c.unread, c.last_message_at, c.last_inbound_at, NULL::varchar, NULL::bytea
            FROM comm.chat_contacts c WHERE c.id = @id
            """, ("id", contactId)).ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct)) contact = ReadContact(reader);
        }
        if (contact is null) return null;

        var messages = new List<ChatMessageView>();
        await using (var reader = await Cmd(conn, null, """
            SELECT * FROM (
                SELECT id, direction, kind, body_encrypted, status, error, sent_by, at, seq
                FROM comm.chat_messages WHERE contact_id = @id ORDER BY at DESC, seq DESC LIMIT 300
            ) last ORDER BY at, seq
            """, ("id", contactId)).ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) messages.Add(ReadMessage(reader));
        }

        return new ChatThread(contact, messages);
    }

    public async Task<bool> MarkReadAsync(Guid contactId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await Cmd(conn, null, "UPDATE comm.chat_contacts SET unread = 0 WHERE id = @id", ("id", contactId)).ExecuteNonQueryAsync(ct) == 1;
    }

    /// <returns>(unread messages, chats with unread messages)</returns>
    public async Task<(int Messages, int Chats)> UnreadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var reader = await Cmd(conn, null,
            "SELECT COALESCE(SUM(unread), 0)::int, COUNT(*) FILTER (WHERE unread > 0)::int FROM comm.chat_contacts").ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    public async Task<ReplyResult> ReplyAsync(Guid contactId, string? text, string operatorName, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return new(ReplyOutcome.Invalid, null, "Type a message first.");
        if (text.Length > MaxReplyLength) return new(ReplyOutcome.Invalid, null, $"A WhatsApp message can be at most {MaxReplyLength} characters.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        byte[]? encryptedNumber = null;
        DateTime? lastInbound = null;
        await using (var reader = await Cmd(conn, null, "SELECT wa_id_encrypted, last_inbound_at FROM comm.chat_contacts WHERE id = @id", ("id", contactId)).ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                encryptedNumber = (byte[])reader[0];
                lastInbound = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            }
        }
        if (encryptedNumber is null) return new(ReplyOutcome.NotFound, null, null);

        var now = Now();
        if (lastInbound is null || now - lastInbound.Value >= Window)
            return new(ReplyOutcome.WindowClosed, null,
                "More than 24 hours since their last message: WhatsApp only allows an approved template now, not a free-text reply.");

        var id = Guid.CreateVersion7();
        var user = Trim(operatorName, 64);
        await Cmd(conn, null, """
            INSERT INTO comm.chat_messages (id, contact_id, direction, kind, body_encrypted, status, sent_by, at)
            VALUES (@id, @contact, 'out', 'text', @body, 'sending', @user, @at)
            """, ("id", id), ("contact", contactId), ("body", crypto.Encrypt(text)), ("user", user), ("at", now)).ExecuteNonQueryAsync(ct);

        var result = await sender.SendTextAsync(crypto.Decrypt(encryptedNumber), text, ct);

        await Cmd(conn, null, """
            UPDATE comm.chat_messages SET status = @status, provider_message_id = @wamid, error = @error WHERE id = @id;
            UPDATE comm.chat_contacts SET last_message_at = GREATEST(last_message_at, @at), unread = 0 WHERE id = @contact;
            """,
            ("status", result.Sent ? "sent" : "failed"), ("wamid", result.ProviderMessageId), ("error", Trim(result.Error, 200)),
            ("id", id), ("at", now), ("contact", contactId)).ExecuteNonQueryAsync(ct);

        var view = new ChatMessageView(id, "out", "text", text, result.Sent ? "sent" : "failed", Trim(result.Error, 200), user, now);
        logger.LogInformation("WhatsApp Inbox: reply by {User:l} {Outcome:l}.", user, result.Sent ? "sent" : "FAILED: " + result.Error);
        return new(result.Sent ? ReplyOutcome.Sent : ReplyOutcome.Failed, view, result.Error);
    }

    /// <summary>Chats with no message for Inbox:RetentionDays are deleted with their messages.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var cutoff = Now().AddDays(-Math.Max(1, options.Value.RetentionDays));
        await using var db = await factory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await Cmd(conn, null, "DELETE FROM comm.chat_contacts WHERE last_message_at < @cutoff", ("cutoff", cutoff)).ExecuteNonQueryAsync(ct);
    }

    // ── Plumbing ────────────────────────────────────────────────────────────

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private ChatContactView ReadContact(NpgsqlDataReader r)
    {
        var waId = SafeDecrypt((byte[])r[2]) ?? "";
        DateTime? lastInbound = r.IsDBNull(5) ? null : r.GetDateTime(5);
        var closes = lastInbound?.Add(Window);
        string? preview = null;
        if (!r.IsDBNull(7))
        {
            preview = SafeDecrypt((byte[])r[7]);
            if (preview is { Length: > 80 }) preview = preview[..80] + "…";
        }
        return new ChatContactView(
            r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), "+" + waId, r.GetInt32(3), r.GetDateTime(4), lastInbound,
            closes is not null && closes > Now(), closes, preview, r.IsDBNull(6) ? null : r.GetString(6));
    }

    private ChatMessageView ReadMessage(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), SafeDecrypt((byte[])r[3]) ?? "[unreadable]", r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetDateTime(7));

    private string? SafeDecrypt(byte[] blob)
    {
        try { return crypto.Decrypt(blob); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    private static string? Trim(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : value.Trim()[..max];

    private static async Task<NpgsqlConnection> OpenAsync(CommDbContext db, CancellationToken ct)
    {
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        return conn;
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
        {
            var p = value switch
            {
                null => new NpgsqlParameter(name, NpgsqlDbType.Varchar) { Value = DBNull.Value },
                DateTime d => new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(d, DateTimeKind.Utc) },
                _ => new NpgsqlParameter(name, value),
            };
            cmd.Parameters.Add(p);
        }
        return cmd;
    }
}
