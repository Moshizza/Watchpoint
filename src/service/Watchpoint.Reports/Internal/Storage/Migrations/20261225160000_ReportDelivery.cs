#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Reports.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class ReportDelivery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "delivered_at", schema: "wp_reports", table: "runs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>(name: "notice", schema: "wp_reports", table: "schedules", type: "text", nullable: true);

        // Nobody waits for a message about the reports of before.
        migrationBuilder.Sql("UPDATE wp_reports.runs SET delivered_at = finished_at WHERE schedule IS NOT NULL AND finished_at IS NOT NULL");
        migrationBuilder.CreateIndex(name: "ix_runs_finished_at", schema: "wp_reports", table: "runs", column: "finished_at", filter: "schedule IS NOT NULL AND delivered_at IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_runs_finished_at", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "delivered_at", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "notice", schema: "wp_reports", table: "schedules");
    }
}
