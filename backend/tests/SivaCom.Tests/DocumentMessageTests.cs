using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SivaCom.Data;
using SivaCom.Data.Providers;
using SivaCom.Data.Services;

namespace SivaCom.Tests;

/// <summary>
/// Bills and prescriptions carry their PDF to WhatsApp as the template's
/// document header; the Common template carries a name and a message. These
/// pin what is accepted, that the PDF reaches the provider and is wiped once
/// sent, and that the header goes to WhatsApp by media id, never by link.
/// </summary>
public sealed class DocumentMessageTests : IAsyncLifetime
{
    private readonly Harness h = new();
    public Task InitializeAsync() => h.InitializeAsync();
    public Task DisposeAsync() => h.DisposeAsync();

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% a tiny but real-looking pdf\n%%EOF");

    private async Task<CallerContext> AppAsync()
    {
        var app = await h.AppAsync("hms-web");
        await h.Applications.SetTemplateAsync(app.ApplicationId, new TemplateView(MessagePurpose.Bill, "bill", "en", 0, ["name"]), default);
        await h.Applications.SetTemplateAsync(app.ApplicationId, new TemplateView(MessagePurpose.Prescription, "prescription", "en", 0, ["name"]), default);
        await h.Applications.SetTemplateAsync(app.ApplicationId, new TemplateView(MessagePurpose.Common, "common", "en", 2), default);
        return app;
    }

    [Fact]
    public async Task A_bill_reaches_the_provider_with_its_pdf_and_the_pdf_is_wiped_once_sent()
    {
        var app = await AppAsync();
        var r = await h.Messages.QueueDocumentAsync(app, MessagePurpose.Bill, "bill-00000001", "9876543210", ["Ravi Kumar"],
            "bill-PH0001.pdf", Convert.ToBase64String(Pdf), default);
        Assert.Equal(Outcome.Queued, r.Outcome);

        h.Provider.Script.Enqueue(ProviderResult.Accepted("wamid.B1"));
        Assert.Equal(1, await h.Outbox.ProcessBatchAsync(default));

        var sent = Assert.Single(h.Provider.Sent);
        Assert.Equal(MessagePurpose.Bill, sent.Purpose);
        Assert.Equal("bill", sent.TemplateName);
        Assert.Equal(["name"], sent.ParameterNames);
        Assert.Equal("bill-PH0001.pdf", sent.Document!.FileName);
        Assert.Equal(Pdf, sent.Document.Content);

        await using var db = h.Db.Context();
        Assert.Null((await db.Messages.SingleAsync()).PayloadEncrypted);
    }

    [Fact]
    public async Task Only_a_pdf_of_at_most_5_MB_on_a_bill_or_prescription_is_accepted()
    {
        var app = await AppAsync();
        Task<QueueMessageResult> Q(MessagePurpose p, string name, byte[] content, string reference = "doc-00000001") =>
            h.Messages.QueueDocumentAsync(app, p, reference, "9876543210", ["Ravi"], name, Convert.ToBase64String(content), default);

        Assert.Equal(Outcome.InvalidRequest, (await Q(MessagePurpose.Bill, "bill.pdf", Encoding.ASCII.GetBytes("not a pdf"))).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await Q(MessagePurpose.Bill, "bill.exe", Pdf)).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await Q(MessagePurpose.Bill, "../bill.pdf", Pdf)).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await Q(MessagePurpose.Common, "bill.pdf", Pdf)).Outcome);

        var big = new byte[MessageService.MaxDocumentBytes + 1];
        Pdf.CopyTo(big, 0);
        Assert.Equal(Outcome.InvalidRequest, (await Q(MessagePurpose.Bill, "bill.pdf", big)).Outcome);

        Assert.Equal(Outcome.Queued, (await Q(MessagePurpose.Prescription, "prescription-V1.pdf", Pdf)).Outcome);
    }

    [Fact]
    public async Task A_common_message_takes_the_name_and_the_message()
    {
        var app = await AppAsync();
        Assert.Equal(Outcome.Queued, (await h.Messages.QueueCommonAsync(app, "common-0000001", "9876543210", ["Ravi", "Your report is ready."], default)).Outcome);
        Assert.Equal(Outcome.InvalidRequest, (await h.Messages.QueueCommonAsync(app, "common-0000002", "9876543210", ["Ravi"], default)).Outcome);
    }

    [Fact]
    public void The_document_header_names_the_uploaded_media_never_a_link()
    {
        var message = new ProviderMessage(Guid.NewGuid(), MessagePurpose.Bill, "919876543210", "bill", "en", ["Ravi"], ["name"],
            new ProviderDocument("bill.pdf", Pdf));
        var http = new RecordingHandler();
        var provider = new WhatsAppCloudProvider(new HttpClient(http),
            Microsoft.Extensions.Options.Options.Create(new WhatsAppOptions { AccessToken = "t", PhoneNumberId = "123" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WhatsAppCloudProvider>.Instance);

        var result = provider.SendAsync(message, default).GetAwaiter().GetResult();

        Assert.Equal(ProviderResultKind.Accepted, result.Kind);
        Assert.Equal(2, http.Seen.Count);
        Assert.EndsWith("/123/media", http.Seen[0].Uri);
        Assert.Contains("application/pdf", http.Seen[0].Body);
        var send = JsonDocument.Parse(http.Seen[1].Body).RootElement.GetProperty("template").GetProperty("components");
        var header = send[0];
        Assert.Equal("header", header.GetProperty("type").GetString());
        var doc = header.GetProperty("parameters")[0].GetProperty("document");
        Assert.Equal("media-1", doc.GetProperty("id").GetString());
        Assert.Equal("bill.pdf", doc.GetProperty("filename").GetString());
        Assert.False(doc.TryGetProperty("link", out _));
        Assert.Equal("name", send[1].GetProperty("parameters")[0].GetProperty("parameter_name").GetString());
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string Uri, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var body = request.RequestUri!.AbsolutePath.EndsWith("/media") ? """{"id":"media-1"}""" : """{"messages":[{"id":"wamid.X"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}

/// <summary>The signed-request size limit is per endpoint: a full reminder batch and a PDF fit, an oversized OTP call does not.</summary>
public sealed class RequestSizeTests : IAsyncLifetime
{
    private readonly TestDb _db = new();
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("IgnoreLocalSettings", "true");
            b.UseSetting("Database:ConnectionString", _db.ConnectionString);
            b.UseSetting("Database:MigrateOnStartup", "false");
            b.UseSetting("Worker:Enabled", "false");
            b.UseSetting("Admin:Username", "ops");
            b.UseSetting("Admin:Password", "ops-password-for-tests");
        });
        _ = _factory.Server;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _db.DisposeAsync();
    }

    private async Task<HttpClient> ClientAsync()
    {
        var apps = _factory.Services.GetRequiredService<ApplicationService>();
        var (app, key) = (await apps.RegisterAsync("hms-web", "HMS", "test", default))!.Value;
        await apps.SetTemplateAsync(app.Id, new TemplateView(MessagePurpose.PasswordResetOtp, "otp", "en", 1), default);
        await apps.SetTemplateAsync(app.Id, new TemplateView(MessagePurpose.Reminder, "reminder", "en", 0, ["name", "msg1", "msg2"]), default);
        await apps.SetTemplateAsync(app.Id, new TemplateView(MessagePurpose.Bill, "bill", "en", 0, ["name"]), default);
        return _factory.CreateDefaultClient(new SigningHandler(key.ClientId, key.KeyId, key.Secret));
    }

    [Fact]
    public async Task A_full_batch_of_100_reminders_is_accepted()
    {
        var client = await ClientAsync();
        var items = Enumerable.Range(0, 100).Select(i => new
        {
            clientReference = $"reminder-{i:D32}",
            phone = "9876543210",
            parameters = new[] { "Ravi Kumar Venkata Subrahmanyam", "appointment with Dr. Priya Nair at Sunrise Children's Clinic", "Mon, 30 Nov 2026 at 10:30 AM." },
        }).ToArray();

        var r = await client.PostAsJsonAsync("/api/v1/messages/reminders", new { items });

        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(100, body.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public async Task A_pdf_is_accepted_on_documents_but_a_large_body_is_refused_elsewhere()
    {
        var client = await ClientAsync();
        var pdf = new byte[300 * 1024];
        "%PDF-1.7"u8.CopyTo(pdf);

        var doc = await client.PostAsJsonAsync("/api/v1/messages/documents", new
        {
            purpose = "Bill", clientReference = "bill-00000001", phone = "9876543210", parameters = new[] { "Ravi" },
            fileName = "bill-PH0001.pdf", contentBase64 = Convert.ToBase64String(pdf),
        });
        Assert.Equal(HttpStatusCode.Accepted, doc.StatusCode);

        var otp = await client.PostAsJsonAsync("/api/v1/otp/challenges", new
        {
            resetReference = "reset-0001", userReference = new string('u', 20 * 1024), phone = "9876543210",
        });
        Assert.Equal(HttpStatusCode.Unauthorized, otp.StatusCode);
    }
}
