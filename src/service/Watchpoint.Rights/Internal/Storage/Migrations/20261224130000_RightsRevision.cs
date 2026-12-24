#pragma warning disable IDE0005

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Rights.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class RightsRevision : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "revision",
            schema: "wp_rights",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                value = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_revision", x => x.id);
            });

        migrationBuilder.Sql("INSERT INTO wp_rights.revision (id, value) VALUES (1, 1);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "revision", schema: "wp_rights");
    }
}
