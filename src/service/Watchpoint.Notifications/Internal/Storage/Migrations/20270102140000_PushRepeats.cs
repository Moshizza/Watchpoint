#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class PushRepeats : Migration
{
    private const string Schema = "wp_notifications";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "throttled_at", schema: Schema, table: "push_site", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>(name: "quiet_calendar", schema: Schema, table: "messages", type: "text", nullable: true);
        migrationBuilder.CreateTable(
            name: "push_repeats",
            schema: Schema,
            columns: table => new
            {
                message_id = table.Column<Guid>(type: "uuid", nullable: false),
                phone_id = table.Column<Guid>(type: "uuid", nullable: false),
                until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                next_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                detailed = table.Column<bool>(type: "boolean", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_push_repeats", x => new { x.message_id, x.phone_id }));
        migrationBuilder.CreateIndex(name: "ix_push_repeats_next_at", schema: Schema, table: "push_repeats", column: "next_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "push_repeats", schema: Schema);
        migrationBuilder.DropColumn(name: "quiet_calendar", schema: Schema, table: "messages");
        migrationBuilder.DropColumn(name: "throttled_at", schema: Schema, table: "push_site");
    }
}
