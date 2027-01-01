using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class AddChipKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE wp_licensing.node_footprints ADD COLUMN chip_key text NULL;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "chip_key", schema: "wp_licensing", table: "node_footprints");
    }
}
