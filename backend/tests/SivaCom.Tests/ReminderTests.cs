using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SivaCom.Data;
using SivaCom.Data.Providers;
using SivaCom.Data.Services;

namespace SivaCom.Tests;

/// <summary>
/// Reminders arrive in batches and go out on a template with named
/// parameters. These pin that each item stands on its own, that a retried
/// batch sends nothing twice, and that the names reach WhatsApp.
/// </summary>
public sealed class ReminderTests : IAsyncLifetime
{
    private readonly Harness h = new();
    public Task InitializeAsync() => h.InitializeAsync();
    public Task DisposeAsync() => h.DisposeAsync();

    private static readonly string[] Names = ["name", "msg1", "msg2"];

    private async Task<CallerContext> AppWithReminderAsync()
    {
        var app = await h.AppAsync("hms-web");
        await h.Applications.SetTemplateAsync(app.ApplicationId,
            new TemplateView(MessagePurpose.Reminder, "reminder", "en", 0, Names), default);
        return app;
    }

    private static (string, string, IReadOnlyList<string>) Item(string reference, string phone, string name = "Ravi Kumar") =>
        (reference, phone, [name, "appointment with Dr. Rao at Sunrise Clinic", "Mon, 30 Nov 2026 at 10:30 AM"]);

    [Fact]
    public async Task Each_item_is_judged_on_its_own()
    {
        var app = await AppWithReminderAsync();

        var r = await h.Messages.QueueRemindersAsync(app,
            [Item("reminder-0000001", "9876543210"), Item("reminder-0000002", "12"), Item("reminder-0000003", "9876500000", name: "")], default);

        Assert.Equal(Outcome.Queued, r.Outcome);
        Assert.Equal([Outcome.Queued, Outcome.InvalidRequest, Outcome.InvalidRequest], r.Items.Select(i => i.Result.Outcome));
        Assert.Equal(["reminder-0000001", "reminder-0000002", "reminder-0000003"], r.Items.Select(i => i.ClientReference));

        await using var db = h.Db.Context();
        var m = await db.Messages.SingleAsync();
        Assert.Equal(MessagePurpose.Reminder, m.Purpose);
        Assert.Equal("reminder", m.TemplateName);
    }

    [Fact]
    public async Task A_retried_batch_sends_nothing_twice()
    {
        var app = await AppWithReminderAsync();
        var batch = new[] { Item("reminder-0000001", "9876543210"), Item("reminder-0000002", "9876500000") };

        var first = await h.Messages.QueueRemindersAsync(app, batch, default);
        var again = await h.Messages.QueueRemindersAsync(app, batch, default);

        Assert.Equal(first.Items.Select(i => i.Result.MessageId), again.Items.Select(i => i.Result.MessageId));
        await using var db = h.Db.Context();
        Assert.Equal(2, await db.Messages.CountAsync());
    }

    [Fact]
    public async Task The_whole_batch_is_refused_without_a_template_or_when_malformed()
    {
        var noTemplate = await h.AppAsync("other-app");
        Assert.Equal(Outcome.InvalidRequest, (await h.Messages.QueueRemindersAsync(noTemplate, [Item("reminder-0000001", "9876543210")], default)).Outcome);

        var app = await AppWithReminderAsync();
        Assert.Equal(Outcome.InvalidRequest, (await h.Messages.QueueRemindersAsync(app, [], default)).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await h.Messages.QueueRemindersAsync(app,
            [Item("reminder-0000001", "9876543210"), Item("reminder-0000001", "9876500000")], default)).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await h.Messages.QueueRemindersAsync(app,
            Enumerable.Range(0, MessageService.MaxBatch + 1).Select(i => Item($"reminder-{i:D7}", "9876543210")).ToList(), default)).Outcome);
    }

    [Fact]
    public async Task The_worker_hands_the_parameter_names_to_the_provider()
    {
        var app = await AppWithReminderAsync();
        await h.Messages.QueueRemindersAsync(app, [Item("reminder-0000001", "9876543210")], default);
        h.Provider.Script.Enqueue(ProviderResult.Accepted("wamid.R1"));

        Assert.Equal(1, await h.Outbox.ProcessBatchAsync(default));

        var sent = Assert.Single(h.Provider.Sent);
        Assert.Equal(MessagePurpose.Reminder, sent.Purpose);
        Assert.Equal(Names, sent.ParameterNames);
        Assert.Equal("Ravi Kumar", sent.Parameters[0]);
    }

    [Fact]
    public void Named_parameters_go_to_WhatsApp_with_their_names_and_positional_ones_without()
    {
        var named = new ProviderMessage(Guid.NewGuid(), MessagePurpose.Reminder, "919876543210", "reminder", "en", ["Ravi", "a", "b"], Names);
        var json = JsonSerializer.Serialize(WhatsAppCloudProvider.BodyParameters(named));
        Assert.Contains("\"parameter_name\":\"name\"", json);
        Assert.Contains("\"parameter_name\":\"msg2\"", json);

        var positional = named with { ParameterNames = null };
        Assert.DoesNotContain("parameter_name", JsonSerializer.Serialize(WhatsAppCloudProvider.BodyParameters(positional)));
    }

    [Fact]
    public async Task The_config_file_sets_a_named_reminder_template()
    {
        var file = new ConfiguredApplication
        {
            Code = "hms-web",
            Name = "Sivayaan HMS",
            Keys = [new ConfiguredKey { KeyId = "k1", Secret = "secret-a-0123456789abcdefghijklmnopqrstuv" }],
            Templates = new ConfiguredTemplates
            {
                PasswordResetOtp = new ConfiguredTemplate { Name = "sivayaan_otp" },
                Reminder = new ConfiguredTemplate { Name = "reminder", ParameterNames = [.. Names] },
            },
        };
        await new ConfiguredApplicationsSync(h.Db.Factory, h.Crypto, h.Time).ApplyAsync([file], default);

        await using var db = h.Db.Context();
        var t = await db.ApplicationTemplates.SingleAsync(x => x.Purpose == MessagePurpose.Reminder);
        Assert.Equal(3, t.ParameterCount);
        Assert.Equal("name,msg1,msg2", t.ParameterNames);
    }

    [Fact]
    public void A_bad_reminder_template_in_the_file_is_refused_with_a_reason()
    {
        ConfiguredApplication With(ConfiguredTemplate t) => new()
        {
            Code = "hms-web", Name = "HMS",
            Keys = [new ConfiguredKey { KeyId = "k1", Secret = new string('x', 32) }],
            Templates = new ConfiguredTemplates { Reminder = t },
        };

        Assert.Contains(ConfiguredApplicationsSync.Validate([With(new() { Name = "reminder", ParameterNames = ["Name", "msg1"] })]),
            e => e.Contains("'Name'"));
        Assert.Contains(ConfiguredApplicationsSync.Validate([With(new() { Name = "reminder", Parameters = 2, ParameterNames = ["name", "msg1", "msg2"] })]),
            e => e.Contains("Parameters is 2"));
        Assert.Contains(ConfiguredApplicationsSync.Validate([With(new() { Name = "reminder" })]),
            e => e.Contains("Parameters must be 1–10"));
        Assert.Empty(ConfiguredApplicationsSync.Validate([With(new() { Name = "reminder", ParameterNames = ["name", "msg1", "msg2"] })]));
    }

    private static readonly string[] AppointmentNames =
        ["patient_name", "hospital_name", "doctor_name", "appointment_date", "appointment_time", "phone_number"];

    [Fact]
    public async Task Appointment_reminders_go_on_their_own_template_set_from_the_file()
    {
        // From the config file: the template row it writes.
        var file = new ConfiguredApplication
        {
            Code = "hms-config",
            Name = "Sivayaan HMS",
            Keys = [new ConfiguredKey { KeyId = "k1", Secret = "secret-a-0123456789abcdefghijklmnopqrstuv" }],
            Templates = new ConfiguredTemplates
            {
                Reminder = new ConfiguredTemplate { Name = "hms_followup_reminder", ParameterNames = ["patient_name", "hospital_name", "followup_date", "phone_number"] },
                AppointmentReminder = new ConfiguredTemplate { Name = "hms_appointment_reminder", ParameterNames = [.. AppointmentNames] },
            },
        };
        Assert.Empty(ConfiguredApplicationsSync.Validate([file]));
        await new ConfiguredApplicationsSync(h.Db.Factory, h.Crypto, h.Time).ApplyAsync([file], default);
        await using (var check = h.Db.Context())
        {
            var t = await check.ApplicationTemplates.SingleAsync(x => x.Purpose == MessagePurpose.AppointmentReminder);
            Assert.Equal(("hms_appointment_reminder", 6, string.Join(',', AppointmentNames)), (t.TemplateName, t.ParameterCount, t.ParameterNames));
        }

        var app = await h.AppAsync("hms-web");
        await h.Applications.SetTemplateAsync(app.ApplicationId,
            new TemplateView(MessagePurpose.Reminder, "hms_followup_reminder", "en", 0, ["patient_name", "hospital_name", "followup_date", "phone_number"]), default);
        await h.Applications.SetTemplateAsync(app.ApplicationId,
            new TemplateView(MessagePurpose.AppointmentReminder, "hms_appointment_reminder", "en", 0, AppointmentNames), default);

        var r = await h.Messages.QueueRemindersAsync(app,
            [("reminder-0000001", "9876543210", ["Ravi Kumar", "Sunrise Clinic", "Dr. Priya Nair", "Mon, 30 Nov 2026", "10:30 AM", "0866 2412345"])],
            default, MessagePurpose.AppointmentReminder);
        Assert.Equal([Outcome.Queued], r.Items.Select(i => i.Result.Outcome));

        // The follow-up template takes four values; six are refused for it.
        var wrong = await h.Messages.QueueRemindersAsync(app,
            [("reminder-0000002", "9876543210", ["Ravi Kumar", "Sunrise Clinic", "Dr. Priya Nair", "Mon, 30 Nov 2026", "10:30 AM", "0866 2412345"])], default);
        Assert.Equal([Outcome.InvalidRequest], wrong.Items.Select(i => i.Result.Outcome));

        // Only reminder purposes may come in on the reminders batch.
        Assert.Equal(Outcome.InvalidRequest,
            (await h.Messages.QueueRemindersAsync(app, [Item("reminder-0000003", "9876543210")], default, MessagePurpose.Bill)).Outcome);

        await using var db = h.Db.Context();
        var m = await db.Messages.SingleAsync();
        Assert.Equal(MessagePurpose.AppointmentReminder, m.Purpose);
        Assert.Equal("hms_appointment_reminder", m.TemplateName);
    }
}
