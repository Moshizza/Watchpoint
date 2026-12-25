using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LicenceImport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "resets", schema: "wp_licensing", table: "clock_guard", type: "integer", nullable: false, defaultValue: 0);

        // One current licence, also when two nodes import at once. Should a database hold several, the latest stays.
        migrationBuilder.Sql("""
            UPDATE wp_licensing.licences SET current = false
            WHERE current = true AND id <> (SELECT id FROM wp_licensing.licences WHERE current = true ORDER BY imported_at DESC, id DESC LIMIT 1);
            """);
        migrationBuilder.DropIndex(name: "ix_licences_current", schema: "wp_licensing", table: "licences");
        migrationBuilder.CreateIndex(name: "ix_licences_current", schema: "wp_licensing", table: "licences", column: "current", unique: true, filter: "current = true");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_licences_current", schema: "wp_licensing", table: "licences");
        migrationBuilder.CreateIndex(name: "ix_licences_current", schema: "wp_licensing", table: "licences", column: "current", filter: "current = true");
        migrationBuilder.DropColumn(name: "resets", schema: "wp_licensing", table: "clock_guard");
    }
}
