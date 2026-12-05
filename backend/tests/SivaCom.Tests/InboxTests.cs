using Microsoft.Extensions.Logging.Abstractions;
using SivaCom.Data;
using SivaCom.Data.Providers;
using SivaCom.Data.Services;

namespace SivaCom.Tests;

/// <summary>The dashboard's WhatsApp Inbox, against a real PostgreSQL database.</summary>
public sealed class InboxTests : IAsyncLifetime
{
    private readonly Harness h = new();
    private readonly FakeSender sender = new();
    public Task InitializeAsync() => h.InitializeAsync();
    public Task DisposeAsync() => h.DisposeAsync();

    private sealed class FakeSender : IChatSender
    {
        public List<(string To, string Text)> Sent { get; } = [];
        public string? FailWith { get; set; }
        public Task<ChatSendResult> SendTextAsync(string to, string text, CancellationToken ct)
        {
            Sent.Add((to, text));
            return Task.FromResult(FailWith is null ? new ChatSendResult($"wamid.out{Sent.Count}", null) : new ChatSendResult(null, FailWith));
        }
    }

    private InboxService Inbox(int retentionDays = 180) => new(h.Db.Factory, h.Crypto, h.Time, sender,
        Microsoft.Extensions.Options.Options.Create(new InboxOptions { RetentionDays = retentionDays }), NullLogger<InboxService>.Instance);

    private InboundMessage In(string id, string text, string from = "919876543210", string? name = "Dr Rao") =>
        new(id, from, name, text, h.Time.GetUtcNow().UtcDateTime);

    [Fact]
    public async Task Incoming_messages_make_one_chat_and_duplicates_are_skipped()
    {
        var inbox = Inbox();
        Assert.Equal(2, await inbox.RecordInboundAsync([In("wamid.1", "Ref: L1"), In("wamid.2", "Hello")], default));
        Assert.Equal(0, await inbox.RecordInboundAsync([In("wamid.1", "Ref: L1")], default)); // Meta's re-delivery

        var page = await inbox.ListAsync(null, 1, 30, default);
        var chat = Assert.Single(page.Items);
        Assert.Equal("Dr Rao", chat.Name);
        Assert.Equal("+919876543210", chat.Phone);
        Assert.Equal(2, chat.Unread);
        Assert.Equal("Hello", chat.Preview);
        Assert.True(chat.WindowOpen);

        Assert.Equal((2, 1), await inbox.UnreadAsync(default));
        Assert.True(await inbox.MarkReadAsync(chat.Id, default));
        Assert.Equal((0, 0), await inbox.UnreadAsync(default));

        var thread = (await inbox.ThreadAsync(chat.Id, default))!;
        Assert.Equal(["Ref: L1", "Hello"], thread.Messages.Select(m => m.Text));
        Assert.All(thread.Messages, m => Assert.Equal("in", m.Direction));
    }

    [Fact]
    public async Task Numbers_and_text_are_stored_encrypted()
    {
        await Inbox().RecordInboundAsync([In("wamid.1", "secret words")], default);
        await using var db = h.Db.Context();
        var conn = (Npgsql.NpgsqlConnection)Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetDbConnection(db.Database);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            "SELECT COUNT(*) FROM comm.chat_messages m JOIN comm.chat_contacts c ON c.id = m.contact_id " +
            "WHERE encode(m.body_encrypted, 'escape') LIKE '%secret%' OR encode(c.wa_id_encrypted, 'escape') LIKE '%9876543210%'", conn);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Reply_inside_the_window_is_sent_and_ticks_only_move_forward()
    {
        var inbox = Inbox();
        await inbox.RecordInboundAsync([In("wamid.1", "Ref: L1")], default);
        var chat = (await inbox.ListAsync(null, 1, 30, default)).Items.Single();

        var result = await inbox.ReplyAsync(chat.Id, "  Thanks! Demo at 4pm?  ", "ops", default);
        Assert.Equal(ReplyOutcome.Sent, result.Outcome);
        Assert.Equal(("919876543210", "Thanks! Demo at 4pm?"), sender.Sent.Single());

        await inbox.ApplyStatusesAsync([new StatusUpdate("wamid.out1", MessageStatus.Read, DateTime.UtcNow, null)], default);
        await inbox.ApplyStatusesAsync([new StatusUpdate("wamid.out1", MessageStatus.Delivered, DateTime.UtcNow, null)], default);

        var reply = (await inbox.ThreadAsync(chat.Id, default))!.Messages.Last();
        Assert.Equal("out", reply.Direction);
        Assert.Equal("read", reply.Status);
        Assert.Equal("ops", reply.SentBy);
    }

    [Fact]
    public async Task Reply_after_24_hours_is_refused_without_calling_WhatsApp()
    {
        var inbox = Inbox();
        await inbox.RecordInboundAsync([In("wamid.1", "Hi")], default);
        var chat = (await inbox.ListAsync(null, 1, 30, default)).Items.Single();

        h.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(ReplyOutcome.WindowClosed, (await inbox.ReplyAsync(chat.Id, "hello", "ops", default)).Outcome);
        Assert.Empty(sender.Sent);
        Assert.False((await inbox.ListAsync(null, 1, 30, default)).Items.Single().WindowOpen);
    }

    [Fact]
    public async Task Failed_reply_is_kept_and_marked_failed()
    {
        var inbox = Inbox();
        await inbox.RecordInboundAsync([In("wamid.1", "Hi")], default);
        var chat = (await inbox.ListAsync(null, 1, 30, default)).Items.Single();
        sender.FailWith = "WhatsApp 400 (#131047) Re-engagement message";

        var result = await inbox.ReplyAsync(chat.Id, "hello", "ops", default);
        Assert.Equal(ReplyOutcome.Failed, result.Outcome);
        var last = (await inbox.ThreadAsync(chat.Id, default))!.Messages.Last();
        Assert.Equal("failed", last.Status);
        Assert.Contains("131047", last.Error);
    }

    [Fact]
    public async Task Search_by_number_or_name()
    {
        var inbox = Inbox();
        await inbox.RecordInboundAsync([In("wamid.1", "a"), In("wamid.2", "b", from: "919000000001", name: "Tirumala Medical")], default);

        Assert.Equal("Tirumala Medical", (await inbox.ListAsync("tirumala", 1, 30, default)).Items.Single().Name);
        Assert.Equal("Dr Rao", (await inbox.ListAsync("98765 43210", 1, 30, default)).Items.Single().Name);
        Assert.Equal(2, (await inbox.ListAsync(null, 1, 30, default)).Total);
    }

    [Fact]
    public async Task Old_chats_are_swept()
    {
        var inbox = Inbox(retentionDays: 30);
        await inbox.RecordInboundAsync([In("wamid.1", "old")], default);
        h.Time.Advance(TimeSpan.FromDays(31));
        await inbox.RecordInboundAsync([In("wamid.2", "new", from: "919000000001")], default);

        Assert.Equal(1, await inbox.SweepAsync(default));
        Assert.Equal("+919000000001", (await inbox.ListAsync(null, 1, 30, default)).Items.Single().Phone);
    }
}
