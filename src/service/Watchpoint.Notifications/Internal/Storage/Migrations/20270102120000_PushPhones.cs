#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class PushPhones : Migration
{
    private const string Schema = "wp_notifications";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "push_site",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                site_id = table.Column<string>(type: "text", nullable: false),
                relays = table.Column<string>(type: "jsonb", nullable: false),
                registered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                problem = table.Column<string>(type: "text", nullable: true),
                problem_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_push_site", x => x.id));
        migrationBuilder.CreateTable(
            name: "push_phones",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                platform = table.Column<short>(type: "smallint", nullable: false),
                app_bundle = table.Column<string>(type: "text", nullable: false),
                language = table.Column<string>(type: "text", nullable: false),
                device_hash = table.Column<string>(type: "text", nullable: false),
                secret_id = table.Column<Guid>(type: "uuid", nullable: false),
                relay_token = table.Column<string>(type: "text", nullable: true),
                registered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                renewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                problem = table.Column<string>(type: "text", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_push_phones", x => x.id));
        migrationBuilder.CreateTable(
            name: "push_removals",
            schema: Schema,
            columns: table => new
            {
                relay_token = table.Column<string>(type: "text", nullable: false),
                removed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_push_removals", x => x.relay_token));
        migrationBuilder.CreateIndex(name: "ix_push_phones_user_id", schema: Schema, table: "push_phones", column: "user_id");
        migrationBuilder.CreateIndex(name: "ix_push_phones_device_hash", schema: Schema, table: "push_phones", column: "device_hash", unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "push_removals", schema: Schema);
        migrationBuilder.DropTable(name: "push_phones", schema: Schema);
        migrationBuilder.DropTable(name: "push_site", schema: Schema);
    }
}
