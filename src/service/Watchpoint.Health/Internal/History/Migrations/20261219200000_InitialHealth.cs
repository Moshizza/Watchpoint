#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Health.Internal.History.Migrations;

/// <inheritdoc />
internal sealed partial class InitialHealth : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_health");

        migrationBuilder.CreateTable(
            name: "metrics_5m",
            schema: "wp_health",
            columns: table => new
            {
                node_id = table.Column<Guid>(type: "uuid", nullable: false),
                item_id = table.Column<string>(type: "text", nullable: false),
                metric = table.Column<string>(type: "text", nullable: false),
                bucket = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                min = table.Column<decimal>(type: "numeric", nullable: false),
                avg = table.Column<decimal>(type: "numeric", nullable: false),
                max = table.Column<decimal>(type: "numeric", nullable: false),
                count = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_metrics_5m", x => new { x.node_id, x.item_id, x.metric, x.bucket }));

        migrationBuilder.CreateIndex(name: "IX_metrics_5m_bucket", schema: "wp_health", table: "metrics_5m", column: "bucket");
        migrationBuilder.CreateIndex(name: "IX_metrics_5m_item_id_bucket", schema: "wp_health", table: "metrics_5m", columns: ["item_id", "bucket"]);

        migrationBuilder.CreateTable(
            name: "settings",
            schema: "wp_health",
            columns: table => new
            {
                key = table.Column<string>(type: "text", nullable: false),
                value = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: true),
            },
            constraints: table => table.PrimaryKey("PK_settings", x => x.key));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "settings", schema: "wp_health");
        migrationBuilder.DropTable(name: "metrics_5m", schema: "wp_health");
    }
}
