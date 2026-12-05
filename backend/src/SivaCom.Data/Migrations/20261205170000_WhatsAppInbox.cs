using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SivaCom.Data.Migrations
{
    /// <summary>
    /// The WhatsApp Inbox: people who message our number, and the chat in both
    /// directions. Read and written with SQL by InboxService, not mapped as EF
    /// entities, so the model snapshot is unchanged by this migration.
    /// Phone numbers and message text are stored encrypted (Crypto); the number
    /// is found by its keyed HMAC.
    /// </summary>
    [DbContext(typeof(CommDbContext))]
    [Migration("20261205170000_WhatsAppInbox")]
    public partial class WhatsAppInbox : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE comm.chat_contacts (
                    id               uuid PRIMARY KEY,
                    wa_id_hmac       bytea NOT NULL,
                    wa_id_encrypted  bytea NOT NULL,
                    name             varchar(120),
                    unread           integer NOT NULL DEFAULT 0,
                    last_message_at  timestamp with time zone NOT NULL,
                    last_inbound_at  timestamp with time zone,
                    created_at       timestamp with time zone NOT NULL
                );
                CREATE UNIQUE INDEX ix_chat_contacts_wa_id_hmac ON comm.chat_contacts (wa_id_hmac);
                CREATE INDEX ix_chat_contacts_last_message_at ON comm.chat_contacts (last_message_at DESC);

                CREATE TABLE comm.chat_messages (
                    id               uuid PRIMARY KEY,
                    seq              bigint GENERATED ALWAYS AS IDENTITY,
                    contact_id       uuid NOT NULL REFERENCES comm.chat_contacts (id) ON DELETE CASCADE,
                    direction        varchar(3) NOT NULL CHECK (direction IN ('in', 'out')),
                    provider_message_id varchar(128),
                    kind             varchar(24) NOT NULL,
                    body_encrypted   bytea NOT NULL,
                    status           varchar(16) NOT NULL,
                    error            varchar(200),
                    sent_by          varchar(64),
                    at               timestamp with time zone NOT NULL
                );
                CREATE UNIQUE INDEX ix_chat_messages_provider_message_id ON comm.chat_messages (provider_message_id) WHERE provider_message_id IS NOT NULL;
                CREATE INDEX ix_chat_messages_contact_at ON comm.chat_messages (contact_id, at, seq);
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS comm.chat_messages; DROP TABLE IF EXISTS comm.chat_contacts;");
        }
    }
}
