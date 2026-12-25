using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceFindingsAndTrial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE wp_licensing.licence_findings (
                id uuid PRIMARY KEY,
                kind text NOT NULL,
                node text NOT NULL,
                since timestamp with time zone NOT NULL,
                cleared_at timestamp with time zone NULL);
            CREATE UNIQUE INDEX ix_licence_findings_open ON wp_licensing.licence_findings (kind, node) WHERE cleared_at IS NULL;
            CREATE TABLE wp_licensing.trial (
                installation_id text PRIMARY KEY,
                started_at timestamp with time zone NOT NULL,
                signature text NOT NULL,
                signing_key text NOT NULL);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "licence_findings", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "trial", schema: "wp_licensing");
    }
}
