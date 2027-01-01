using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceWarnings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE wp_licensing.warning_settings (
                id integer PRIMARY KEY,
                version bigint NOT NULL,
                document text NOT NULL,
                updated_at timestamp with time zone NOT NULL,
                updated_by uuid NOT NULL);
            CREATE TABLE wp_licensing.warnings_told (
                id uuid PRIMARY KEY,
                cause text NOT NULL,
                target text NOT NULL,
                request_id uuid NOT NULL,
                told_at timestamp with time zone NOT NULL);
            CREATE INDEX ix_warnings_told_request_id ON wp_licensing.warnings_told (request_id);
            CREATE INDEX ix_warnings_told_told_at ON wp_licensing.warnings_told (told_at);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "warnings_told", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "warning_settings", schema: "wp_licensing");
    }
}
