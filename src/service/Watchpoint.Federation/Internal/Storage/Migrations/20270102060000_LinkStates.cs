#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Federation.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class LinkStates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "link_states",
        schema: "wp_federation",
        columns: table => new
        {
            link_id = table.Column<Guid>(type: "uuid", nullable: false),
            session = table.Column<long>(type: "bigint", nullable: false),
            node = table.Column<string>(type: "text", nullable: false),
            connected = table.Column<bool>(type: "boolean", nullable: false),
            since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
            reason = table.Column<string>(type: "text", nullable: true),
            said = table.Column<bool>(type: "boolean", nullable: false),
            peer_version = table.Column<string>(type: "text", nullable: true),
            protocol = table.Column<int>(type: "integer", nullable: true),
            clock_difference_ms = table.Column<long>(type: "bigint", nullable: true),
            sites = table.Column<string>(type: "jsonb", nullable: false),
        },
        constraints: table =>
        {
            table.PrimaryKey("pk_link_states", x => x.link_id);
            table.ForeignKey("fk_link_states_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
        });

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "link_states", schema: "wp_federation");
}
