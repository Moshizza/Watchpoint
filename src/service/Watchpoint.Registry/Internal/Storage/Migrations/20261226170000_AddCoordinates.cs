using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>The coordinates of the site and of locations, and the address of the site (REG §4); null counts as none.</summary>
internal sealed partial class AddCoordinates : Migration
{
    private static readonly string[] _tables = ["sites", "locations"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var table in _tables)
        {
            migrationBuilder.AddColumn<double>(name: "geo_lat", schema: "wp_registry", table: table, type: "double precision", nullable: true);
            migrationBuilder.AddColumn<double>(name: "geo_lon", schema: "wp_registry", table: table, type: "double precision", nullable: true);
        }

        migrationBuilder.AddColumn<string>(name: "address", schema: "wp_registry", table: "sites", type: "text", nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "address", schema: "wp_registry", table: "sites");
        foreach (var table in _tables)
        {
            migrationBuilder.DropColumn(name: "geo_lon", schema: "wp_registry", table: table);
            migrationBuilder.DropColumn(name: "geo_lat", schema: "wp_registry", table: table);
        }
    }
}
