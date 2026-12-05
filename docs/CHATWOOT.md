# Chatwoot — the WhatsApp team inbox (two-way chat)

With the WhatsApp **Cloud API** there is no phone app for the number: Meta sends
every incoming message to a webhook, once. Chatwoot (free, open source,
self-hosted) is where the team **reads and replies**.

```
Customer ──► Meta ──► SivaCom  ──► CRM       (InboundForward: QR scans, YES/STOP)
                         └──────► Chatwoot  (WebhookRelay: exact copy of every webhook)
Agent replies in Chatwoot ──► Meta Cloud API ──► Customer
```

Meta allows **one** webhook address per app, so **SivaCom keeps it**. Chatwoot
never registers its own; it receives SivaCom's copy.

## 1. Server

A small **Linux** VM with Docker (Ubuntu 24.04, 2 vCPU / 4 GB RAM), separate
from the Windows VM. Install Docker Engine + the compose plugin.

```bash
mkdir ~/chatwoot && cd ~/chatwoot
# copy deploy/chatwoot/docker-compose.yml and .env.template here
cp .env.template .env      # fill every REPLACE-ME (openssl rand -hex 64)
docker compose run --rm rails bundle exec rails db:chatwoot_prepare
docker compose up -d
```

Publish it as **https://chat.sivayaantechnologies.com** → `http://127.0.0.1:3000`,
the same way as SivaCom (a Cloudflare tunnel route, or nginx + Let's Encrypt).
Open it, create the admin account. Signup is off for everyone else
(`ENABLE_ACCOUNT_SIGNUP=false`); add agents under Settings › Agents.

If Chatwoot changes its recommended setup, compare with
https://developers.chatwoot.com/self-hosted/deployment/docker

## 2. WhatsApp inbox (manual setup)

Settings › Inboxes › Add Inbox › WhatsApp › **WhatsApp Cloud** › *manual setup flow*:

| Field | Value |
|---|---|
| Phone number | +91 6304938912 |
| Phone Number ID | the same as SivaCom's `WhatsApp:PhoneNumberId` |
| Business Account ID | WhatsApp Manager › account settings (a different number) |
| Permanent access token | the same system-user token as SivaCom's `WhatsApp:AccessToken` |

**Do NOT let Chatwoot set up the webhook in Meta.** If the screen offers
"webhook callback / subscription", leave it unticked. If Chatwoot did register
itself, open the Meta app › WhatsApp › Configuration and put SivaCom's URL back
(`https://sivacomapi.sivayaantechnologies.com/api/v1/webhooks/whatsapp`), and in
Graph API Explorer check `GET /<WABA_ID>/subscribed_apps` shows no
`override_callback_uri` pointing at Chatwoot.

Note the inbox's **Webhook URL** from the finish screen / Configuration tab.
It looks like `https://chat.sivayaantechnologies.com/webhooks/whatsapp/+916304938912`.

## 3. Point SivaCom's copy at Chatwoot

SivaCom `appsettings.Production.json`:

```json
"WebhookRelay": {
  "Urls": [ "https://chat.sivayaantechnologies.com/webhooks/whatsapp/+916304938912" ],
  "TimeoutSeconds": 10
}
```

Restart SivaCom. Send a WhatsApp message to the number: it appears in
Chatwoot within seconds, and the CRM still gets QR scans. Reply from Chatwoot.

## Rules worth knowing

- **24-hour window.** A free-form reply is only possible within 24 hours of the
  customer's last message. After that, only an approved **template** can be
  sent (Chatwoot lets you pick one).
- **Cost.** Receiving messages and copying webhooks cost nothing. What Meta
  charges for is messages you **send**; check Meta's current WhatsApp pricing
  page — since 1 Oct 2026 replies inside the 24-hour window are charged per
  message too.
- **Failures.** If Chatwoot is down (5xx / timeout), SivaCom answers Meta 503
  and Meta re-delivers; Chatwoot ignores duplicates. A 4xx (wrong URL) is
  logged as `WhatsApp webhook copy … REFUSED` and not retried.
