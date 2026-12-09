#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Maintenance.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialMaintenance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_maintenance");

        migrationBuilder.CreateTable(
            name: "periods",
            schema: "wp_maintenance",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                scope = table.Column<string>(type: "jsonb", nullable: false),
                reason = table.Column<string>(type: "text", nullable: false),
                started_by = table.Column<Guid>(type: "uuid", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expected_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                auto_end = table.Column<bool>(type: "boolean", nullable: false),
                notifications = table.Column<short>(type: "smallint", nullable: false),
                pause_automations = table.Column<bool>(type: "boolean", nullable: false),
                notify_group = table.Column<Guid>(type: "uuid", nullable: true),
                ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ended_by = table.Column<Guid>(type: "uuid", nullable: true),
                end_reason = table.Column<short>(type: "smallint", nullable: true),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_periods", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "impact_tokens",
            schema: "wp_maintenance",
            columns: table => new
            {
                token = table.Column<string>(type: "text", nullable: false),
                actor = table.Column<Guid>(type: "uuid", nullable: false),
                scope_hash = table.Column<string>(type: "text", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_impact_tokens", x => x.token);
            });

        migrationBuilder.CreateIndex(
            name: "ix_periods_ended_at",
            schema: "wp_maintenance",
            table: "periods",
            column: "ended_at",
            filter: "ended_at IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "impact_tokens", schema: "wp_maintenance");
        migrationBuilder.DropTable(name: "periods", schema: "wp_maintenance");
    }
}
