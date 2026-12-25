#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FloodsAndQuotas : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "admitted_at", schema: "wp_notifications", table: "messages", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "summary_id", schema: "wp_notifications", table: "messages", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<bool>(name: "on_duty", schema: "wp_notifications", table: "messages", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.CreateIndex(name: "ix_messages_summary_id", schema: "wp_notifications", table: "messages", column: "summary_id", filter: "summary_id IS NOT NULL");

        migrationBuilder.CreateTable(
            name: "quota_counters",
            schema: "wp_notifications",
            columns: table => new
            {
                scope = table.Column<string>(type: "text", nullable: false),
                window_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                count = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_quota_counters", x => new { x.scope, x.window_start }));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "quota_counters", schema: "wp_notifications");
        migrationBuilder.DropIndex(name: "ix_messages_summary_id", schema: "wp_notifications", table: "messages");
        migrationBuilder.DropColumn(name: "on_duty", schema: "wp_notifications", table: "messages");
        migrationBuilder.DropColumn(name: "summary_id", schema: "wp_notifications", table: "messages");
        migrationBuilder.DropColumn(name: "admitted_at", schema: "wp_notifications", table: "messages");
    }
}
