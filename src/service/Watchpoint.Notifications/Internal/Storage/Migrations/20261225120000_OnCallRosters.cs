#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class OnCallRosters : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "rosters",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_rosters", x => x.id));

        migrationBuilder.CreateTable(
            name: "roster_calls",
            schema: "wp_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                request_id = table.Column<Guid>(type: "uuid", nullable: false),
                after_id = table.Column<Guid>(type: "uuid", nullable: false),
                alarm_id = table.Column<Guid>(type: "uuid", nullable: false),
                due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                settled = table.Column<bool>(type: "boolean", nullable: false),
                step_seconds = table.Column<int>(type: "integer", nullable: false),
                channels = table.Column<string>(type: "jsonb", nullable: true),
                people = table.Column<string>(type: "jsonb", nullable: false),
                turns = table.Column<string>(type: "jsonb", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_roster_calls", x => x.id));

        migrationBuilder.CreateIndex(name: "ix_roster_calls_due_at", schema: "wp_notifications", table: "roster_calls", column: "due_at");
        migrationBuilder.CreateIndex(name: "ix_roster_calls_after_id", schema: "wp_notifications", table: "roster_calls", column: "after_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "roster_calls", schema: "wp_notifications");
        migrationBuilder.DropTable(name: "rosters", schema: "wp_notifications");
    }
}
