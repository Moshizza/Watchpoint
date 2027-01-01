using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>How the product looks at the site (REG §4); null is the standard look.</summary>
internal sealed partial class AddSiteAppearance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "appearance", schema: "wp_registry", table: "sites", type: "jsonb", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "appearance", schema: "wp_registry", table: "sites");
}
