#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Reports.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class ReportSchedules : Migration
{
    private static readonly string[] _byTime = ["schedule", "scheduled_at", "reader"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "schedules",
            schema: "wp_reports",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                owner = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                armed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                problem = table.Column<string>(type: "text", nullable: true),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_schedules", x => x.id);
            });
        migrationBuilder.CreateIndex(name: "ix_schedules_owner", schema: "wp_reports", table: "schedules", column: "owner");
        migrationBuilder.AddColumn<Guid>(name: "schedule", schema: "wp_reports", table: "runs", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "scheduled_at", schema: "wp_reports", table: "runs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>(name: "formats", schema: "wp_reports", table: "runs", type: "jsonb", nullable: false, defaultValue: "[]");
        migrationBuilder.AddColumn<int>(name: "attempt", schema: "wp_reports", table: "runs", type: "integer", nullable: false, defaultValue: 0);
        migrationBuilder.CreateIndex(name: "ix_runs_schedule_scheduled_at_reader", schema: "wp_reports", table: "runs", columns: _byTime, unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_runs_schedule_scheduled_at_reader", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "schedule", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "scheduled_at", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "formats", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "attempt", schema: "wp_reports", table: "runs");
        migrationBuilder.DropTable(name: "schedules", schema: "wp_reports");
    }
}
