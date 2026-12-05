# WhatsApp Inbox (dashboard)

The **WhatsApp Inbox** tab in the SivaCom dashboard is where the team reads
every message people send to the business number and replies to them.
No extra software or server: SivaCom already receives Meta's webhook.

```
Customer ──► Meta ──► SivaCom ──► Inbox (dashboard)      read + reply
                         └──────► CRM (InboundForward)   QR scans, YES / STOP
Reply typed in the Inbox ──► Meta Cloud API ──► Customer
```

## Using it

- The tab shows a green count of unread messages (refreshed every 15 s).
- Chats are newest first; search by name, or by number (10 digits or with 91).
- Open a chat to read it; it is marked read. New messages appear within ~5 s.
- Reply in the box at the bottom: **Enter** sends, **Shift+Enter** is a new line.
  Ticks: ✓ sent, ✓✓ delivered, blue ✓✓ read, ✕ failed (the reason is shown).

## The 24-hour rule (WhatsApp's, not ours)

A free-text reply is only allowed within **24 hours of the customer's last
message**. The chat header says *Reply window open until …* or *closed*.
When closed, only an approved **template** can be sent (for example by HMS
or the CRM through SivaCom's API); when the customer writes again, the
window reopens and you can reply here.

Replies cost money per Meta's current pricing (since 1 Oct 2026 replies inside
the window are charged per message too); receiving messages is free.

## Data and privacy

- Two tables, `comm.chat_contacts` and `comm.chat_messages` (migration
  `20261205170000_WhatsAppInbox`). Numbers and message text are **encrypted**
  with `Security:MasterKey`, like the rest of SivaCom; a number is looked up by
  a keyed HMAC, so a database dump cannot be searched for a known number.
- A chat with no new message for `Inbox:RetentionDays` (default 180) is deleted
  with its messages by the nightly retention sweep.
- Only signed-in dashboard operators can see the Inbox. Each reply records which
  operator sent it.

## Needs

- `WhatsApp:AccessToken` and `PhoneNumberId` set (otherwise a reply is kept and
  shown as *Not sent: WhatsApp is not configured*).
- Meta webhook pointing at SivaCom with the **messages** field subscribed, and
  the Meta app **published** (docs/WHATSAPP_SETUP.md).
- Deploying: run the release as usual; `--migrate` creates the two tables.
  After pulling this change, regenerate `db/full-schema.sql` / `db/migrate.sql`
  with `deploy/New-SchemaScripts.ps1` if you create databases from those scripts.
