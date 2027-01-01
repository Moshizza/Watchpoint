using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceFindingsEnded : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE wp_licensing.licence_findings ADD COLUMN grace_until timestamp with time zone NULL, ADD COLUMN ended_at timestamp with time zone NULL;
            ALTER TABLE wp_licensing.licences ADD COLUMN issued_at timestamp with time zone NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "grace_until", schema: "wp_licensing", table: "licence_findings");
        migrationBuilder.DropColumn(name: "ended_at", schema: "wp_licensing", table: "licence_findings");
        migrationBuilder.DropColumn(name: "issued_at", schema: "wp_licensing", table: "licences");
    }
}
