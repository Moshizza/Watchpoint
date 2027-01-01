using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class AddLicenceRecord : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE TABLE wp_licensing.record (id integer PRIMARY KEY, count bigint NOT NULL, document text NOT NULL);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "record", schema: "wp_licensing");
    }
}
