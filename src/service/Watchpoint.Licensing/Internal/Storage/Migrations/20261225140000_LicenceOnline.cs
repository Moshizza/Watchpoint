using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceOnline : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE wp_licensing.requests ADD COLUMN message text NULL;
            ALTER TABLE wp_licensing.requests ADD COLUMN next_poll_at timestamp with time zone NULL;
            ALTER TABLE wp_licensing.requests ADD COLUMN failures integer NOT NULL DEFAULT 0;
            CREATE TABLE wp_licensing.check_in (
                id integer PRIMARY KEY,
                licence_id text NOT NULL,
                last_success_at timestamp with time zone NULL,
                next_at timestamp with time zone NULL,
                failures integer NOT NULL,
                flag text NULL);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "message", schema: "wp_licensing", table: "requests");
        migrationBuilder.DropColumn(name: "next_poll_at", schema: "wp_licensing", table: "requests");
        migrationBuilder.DropColumn(name: "failures", schema: "wp_licensing", table: "requests");
        migrationBuilder.DropTable(name: "check_in", schema: "wp_licensing");
    }
}
