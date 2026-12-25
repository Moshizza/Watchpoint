using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE wp_licensing.requests (
                id uuid PRIMARY KEY,
                kind text NOT NULL,
                document text NOT NULL,
                sha256 text NOT NULL,
                status text NOT NULL,
                created_at timestamp with time zone NOT NULL,
                created_by uuid NOT NULL);
            CREATE TABLE wp_licensing.installation_key (
                id integer PRIMARY KEY,
                secret_id uuid NOT NULL,
                public_key text NOT NULL);
            CREATE TABLE wp_licensing.node_footprints (
                node_id text PRIMARY KEY,
                version integer NOT NULL,
                components text NOT NULL,
                seen_at timestamp with time zone NOT NULL);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "requests", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "installation_key", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "node_footprints", schema: "wp_licensing");
    }
}
