using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SivaCom.Data.Services;

namespace SivaCom.Tests;

/// <summary>Messages people send us: parsed out of Meta's webhook and handed to the CRM. No database needed.</summary>
public sealed class InboundTests
{
    private static byte[] Webhook(string messagesJson, string contactsJson = "[]") => Encoding.UTF8.GetBytes(
        """
        {"object":"whatsapp_business_account","entry":[{"id":"1","changes":[{"field":"messages","value":{
          "messaging_product":"whatsapp","metadata":{"display_phone_number":"916304938912","phone_number_id":"123"},
          "contacts":CONTACTS,"messages":MESSAGES}}]}]}
        """.Replace("CONTACTS", contactsJson).Replace("MESSAGES", messagesJson));

    [Fact]
    public void Text_message_is_parsed_with_sender_name()
    {
        var body = Webhook(
            """[{"from":"919876543210","id":"wamid.A1","timestamp":"1796486580","type":"text","text":{"body":"Hi Sivayaan, please show me the HMS demo. Ref: L1"}}]""",
            """[{"profile":{"name":"Dr Rao"},"wa_id":"919876543210"}]""");

        var m = Assert.Single(WebhookService.ParseInbound(body));
        Assert.Equal("wamid.A1", m.MessageId);
        Assert.Equal("919876543210", m.From);
        Assert.Equal("Dr Rao", m.Name);
        Assert.Equal("Hi Sivayaan, please show me the HMS demo. Ref: L1", m.Text);
    }

    [Fact]
    public void Buttons_and_other_types_are_parsed()
    {
        var body = Webhook("""
            [{"from":"91111","id":"wamid.B","timestamp":"1","type":"button","button":{"text":"YES","payload":"YES"}},
             {"from":"91111","id":"wamid.C","timestamp":"1","type":"interactive","interactive":{"type":"button_reply","button_reply":{"id":"x","title":"STOP"}}},
             {"from":"91111","id":"wamid.D","timestamp":"1","type":"image","image":{"id":"m"}}]
            """);

        Assert.Equal(["YES", "STOP", "[image message]"], WebhookService.ParseInbound(body).Select(m => m.Text));
    }

    [Fact]
    public void Status_only_webhook_has_no_inbound_messages()
    {
        var body = Encoding.UTF8.GetBytes("""
            {"entry":[{"changes":[{"value":{"statuses":[{"id":"wamid.X","status":"delivered","timestamp":"1"}]}}]}]}
            """);
        Assert.Empty(WebhookService.ParseInbound(body));
        Assert.Single(WebhookService.Parse(body));
    }

    private sealed class FakeCrm(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(string Url, string? Key, string Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri!.ToString(), request.Headers.TryGetValues("X-Api-Key", out var k) ? k.Single() : null,
                await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"matched":true,"leadId":1,"action":"scanned"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static InboundForwarder Forwarder(FakeCrm crm, string url = "https://crm.test/api/whatsapp/inbound") =>
        new(new HttpClient(crm), Options.Create(new InboundForwardOptions { Url = url, ApiKey = "k-123" }), NullLogger<InboundForwarder>.Instance);

    [Fact]
    public async Task Message_is_posted_to_the_crm_once()
    {
        var crm = new FakeCrm(HttpStatusCode.OK);
        var msg = new InboundMessage("wamid." + Guid.NewGuid(), "919876543210", "Dr Rao", "Ref: L1", DateTime.UtcNow);

        Assert.True(await Forwarder(crm).ForwardAllAsync([msg], default));
        Assert.True(await Forwarder(crm).ForwardAllAsync([msg], default)); // Meta's re-delivery

        var call = Assert.Single(crm.Calls);
        Assert.Equal("https://crm.test/api/whatsapp/inbound", call.Url);
        Assert.Equal("k-123", call.Key);
        using var json = JsonDocument.Parse(call.Body);
        Assert.Equal("+919876543210", json.RootElement.GetProperty("from").GetString());
        Assert.Equal("Ref: L1", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("Dr Rao", json.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Crm_failure_asks_meta_to_retry()
    {
        var crm = new FakeCrm(HttpStatusCode.InternalServerError);
        var msg = new InboundMessage("wamid." + Guid.NewGuid(), "919876543210", null, "Ref: L1", DateTime.UtcNow);
        Assert.False(await Forwarder(crm).ForwardAllAsync([msg], default));
    }

    [Fact]
    public async Task Not_configured_drops_without_retry()
    {
        var crm = new FakeCrm(HttpStatusCode.OK);
        var msg = new InboundMessage("wamid." + Guid.NewGuid(), "91", null, "hi", DateTime.UtcNow);
        Assert.True(await Forwarder(crm, url: "").ForwardAllAsync([msg], default));
        Assert.Empty(crm.Calls);
    }

    private sealed class FakeInbox(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(string Url, string? Signature, string Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri!.ToString(),
                request.Headers.TryGetValues("X-Hub-Signature-256", out var v) ? v.Single() : null,
                await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status);
        }
    }

    private static WebhookRelay Relay(FakeInbox inbox, params string[] urls) =>
        new(new HttpClient(inbox), Options.Create(new WebhookRelayOptions { Urls = urls.ToList() }), NullLogger<WebhookRelay>.Instance);

    [Fact]
    public async Task Relay_sends_an_exact_copy_once()
    {
        var inbox = new FakeInbox(HttpStatusCode.OK);
        var body = Encoding.UTF8.GetBytes("""{"entry":[],"n":"%s"}""".Replace("%s", Guid.NewGuid().ToString()));

        Assert.True(await Relay(inbox, "https://chat.test/webhooks/whatsapp/+916304938912").RelayAsync(body, "sha256=ab", default));
        Assert.True(await Relay(inbox, "https://chat.test/webhooks/whatsapp/+916304938912").RelayAsync(body, "sha256=ab", default));

        var call = Assert.Single(inbox.Calls);
        Assert.Equal("sha256=ab", call.Signature);
        Assert.Equal(Encoding.UTF8.GetString(body), call.Body);
    }

    [Fact]
    public async Task Relay_retries_on_5xx_but_not_on_4xx()
    {
        var body = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString());
        Assert.False(await Relay(new FakeInbox(HttpStatusCode.BadGateway), "https://chat.test/a").RelayAsync(body, null, default));
        Assert.True(await Relay(new FakeInbox(HttpStatusCode.NotFound), "https://chat.test/b").RelayAsync(body, null, default));
    }
}
