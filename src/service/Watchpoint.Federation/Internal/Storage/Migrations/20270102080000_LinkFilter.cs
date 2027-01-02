#pragma warning disable IDE0005

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Federation.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LinkFilter : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<string>(name: "filter", schema: "wp_federation", table: "links", type: "jsonb", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "filter", schema: "wp_federation", table: "links");
}
