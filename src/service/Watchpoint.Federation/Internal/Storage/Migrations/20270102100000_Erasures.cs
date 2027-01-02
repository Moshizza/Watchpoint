#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Federation.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class Erasures : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "erasures",
            schema: "wp_federation",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                before = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                person = table.Column<string>(type: "text", nullable: true),
                link_id = table.Column<Guid>(type: "uuid", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_erasures", x => x.id);
                table.ForeignKey("fk_erasures_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "ix_erasures_link_id", schema: "wp_federation", table: "erasures", column: "link_id");
        migrationBuilder.CreateTable(
            name: "open_erasures",
            schema: "wp_federation",
            columns: table => new
            {
                erasure_id = table.Column<Guid>(type: "uuid", nullable: false),
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_open_erasures", x => new { x.erasure_id, x.link_id });
                table.ForeignKey("fk_open_erasures_erasures_erasure_id", x => x.erasure_id, principalSchema: "wp_federation", principalTable: "erasures", principalColumn: "id", onDelete: ReferentialAction.Cascade);
                table.ForeignKey("fk_open_erasures_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "ix_open_erasures_link_id", schema: "wp_federation", table: "open_erasures", column: "link_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "open_erasures", schema: "wp_federation");
        migrationBuilder.DropTable(name: "erasures", schema: "wp_federation");
    }
}
