using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>
/// The colours of the site on top of its skin (REG §4); null is none. A column of their own: a node of the version before does not know it, so
/// it keeps them when it saves the site.
/// </summary>
internal sealed partial class AddSiteColours : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "colours", schema: "wp_registry", table: "sites", type: "jsonb", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "colours", schema: "wp_registry", table: "sites");
}
