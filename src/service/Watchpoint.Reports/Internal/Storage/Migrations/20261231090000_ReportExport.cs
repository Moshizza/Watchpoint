#pragma warning disable IDE0005

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Reports.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class ReportExport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "to_export", schema: "wp_reports", table: "runs", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.CreateIndex(name: "ix_runs_to_export", schema: "wp_reports", table: "runs", column: "to_export", filter: "to_export");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_runs_to_export", schema: "wp_reports", table: "runs");
        migrationBuilder.DropColumn(name: "to_export", schema: "wp_reports", table: "runs");
    }
}
