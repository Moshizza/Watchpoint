#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Reports.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class ReportRuns : Migration
{
    private static readonly string[] _byReader = ["reader", "id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "runs",
            schema: "wp_reports",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                template = table.Column<string>(type: "text", nullable: false),
                template_version = table.Column<long>(type: "bigint", nullable: false),
                reader = table.Column<Guid>(type: "uuid", nullable: false),
                node = table.Column<Guid>(type: "uuid", nullable: false),
                parameters = table.Column<string>(type: "jsonb", nullable: false),
                culture = table.Column<string>(type: "text", nullable: false),
                time_zone = table.Column<string>(type: "text", nullable: false),
                status = table.Column<short>(type: "smallint", nullable: false),
                queued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                outputs = table.Column<string>(type: "jsonb", nullable: false),
                rows = table.Column<long>(type: "bigint", nullable: false),
                error = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_runs", x => x.id);
            });
        migrationBuilder.CreateIndex(name: "ix_runs_reader_id", schema: "wp_reports", table: "runs", columns: _byReader);
        migrationBuilder.CreateIndex(name: "ix_runs_queued_at", schema: "wp_reports", table: "runs", column: "queued_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "runs", schema: "wp_reports");
}
