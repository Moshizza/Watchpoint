using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>The custom field values of a location (REG §4); null counts as none.</summary>
internal sealed partial class AddLocationCustomFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "custom_fields",
            schema: "wp_registry",
            table: "locations",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "custom_fields", schema: "wp_registry", table: "locations");
    }
}
