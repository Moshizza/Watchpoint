using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>The options of a choice (REG §4). <c>default_value</c> is no longer used and goes one release later (STO: expand/contract).</summary>
internal sealed partial class AddCustomFieldOptions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "options",
            schema: "wp_registry",
            table: "custom_fields",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "options", schema: "wp_registry", table: "custom_fields");
    }
}
