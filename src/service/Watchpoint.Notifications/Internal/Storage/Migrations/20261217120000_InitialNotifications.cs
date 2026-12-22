#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialNotifications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_notifications");


        migrationBuilder.CreateTable(
            name: "requests",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                template_key = table.Column<string>(type: "text", nullable: true),
                model = table.Column<string>(type: "jsonb", nullable: false),
                priority = table.Column<short>(type: "smallint", nullable: false),
                context = table.Column<string>(type: "jsonb", nullable: false),
                dedup_key = table.Column<string>(type: "text", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_requests", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "messages",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                request_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                recipient_kind = table.Column<string>(type: "text", nullable: false),
                recipient_id = table.Column<Guid>(type: "uuid", nullable: true),
                recipient_label = table.Column<string>(type: "text", nullable: false),
                address = table.Column<string>(type: "text", nullable: false),
                channel = table.Column<short>(type: "smallint", nullable: false),
                channel_instance = table.Column<string>(type: "text", nullable: true),
                culture = table.Column<string>(type: "text", nullable: false),
                time_zone = table.Column<string>(type: "text", nullable: false),
                subject = table.Column<string>(type: "text", nullable: true),
                body = table.Column<string>(type: "text", nullable: false),
                text_body = table.Column<string>(type: "text", nullable: true),
                priority = table.Column<short>(type: "smallint", nullable: false),
                status = table.Column<short>(type: "smallint", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                claimed_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                provider_message_id = table.Column<string>(type: "text", nullable: true),
                error = table.Column<string>(type: "text", nullable: true),
                alarm_id = table.Column<Guid>(type: "uuid", nullable: true),
                device_id = table.Column<Guid>(type: "uuid", nullable: true),
                alarm_partition = table.Column<int>(type: "integer", nullable: true),
                fallback_channels = table.Column<string>(type: "text", nullable: true),
                attachments = table.Column<string>(type: "text", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_messages", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "channels",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                instance_id = table.Column<string>(type: "text", nullable: false),
                kind = table.Column<short>(type: "smallint", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_channels", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "templates",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                channel = table.Column<short>(type: "smallint", nullable: false),
                culture = table.Column<string>(type: "text", nullable: false),
                subject = table.Column<string>(type: "text", nullable: true),
                body = table.Column<string>(type: "text", nullable: false),
                format = table.Column<short>(type: "smallint", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_templates", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "contacts",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_contacts", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "subscriptions",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_subscriptions", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "verifications",
            schema: "wp_notifications",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                channel = table.Column<short>(type: "smallint", nullable: false),
                address = table.Column<string>(type: "text", nullable: false),
                code_hash = table.Column<string>(type: "text", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                attempts = table.Column<int>(type: "integer", nullable: false),
                verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_verifications", x => new { x.user_id, x.channel });
            });

        migrationBuilder.CreateTable(
            name: "user_settings",
            schema: "wp_notifications",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_settings", x => x.user_id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_requests_dedup_key_created_at",
            schema: "wp_notifications",
            table: "requests",
            columns: new[] { "dedup_key", "created_at" },
            filter: "dedup_key IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ix_requests_created_at",
            schema: "wp_notifications",
            table: "requests",
            column: "created_at");

        migrationBuilder.CreateIndex(
            name: "ix_messages_channel_instance_status_priority_next_attempt_at",
            schema: "wp_notifications",
            table: "messages",
            columns: new[] { "channel_instance", "status", "priority", "next_attempt_at" });

        migrationBuilder.CreateIndex(
            name: "ix_messages_request_id",
            schema: "wp_notifications",
            table: "messages",
            column: "request_id");

        migrationBuilder.CreateIndex(
            name: "ix_messages_alarm_id",
            schema: "wp_notifications",
            table: "messages",
            column: "alarm_id",
            filter: "alarm_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ix_messages_created_at",
            schema: "wp_notifications",
            table: "messages",
            column: "created_at");

        migrationBuilder.CreateIndex(
            name: "ix_messages_provider_message_id",
            schema: "wp_notifications",
            table: "messages",
            column: "provider_message_id",
            filter: "provider_message_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ix_channels_instance_id",
            schema: "wp_notifications",
            table: "channels",
            column: "instance_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_templates_key_channel_culture",
            schema: "wp_notifications",
            table: "templates",
            columns: new[] { "key", "channel", "culture" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_subscriptions_user_id",
            schema: "wp_notifications",
            table: "subscriptions",
            column: "user_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "user_settings", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "verifications", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "subscriptions", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "contacts", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "templates", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "channels", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "messages", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "requests", schema: "wp_notifications");
    }
}
