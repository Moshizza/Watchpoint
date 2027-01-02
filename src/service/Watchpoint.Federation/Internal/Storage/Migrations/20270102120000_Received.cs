#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Federation.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class Received : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "link_cursors",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                log = table.Column<string>(type: "text", nullable: false),
                incarnation = table.Column<string>(type: "text", nullable: false),
                position = table.Column<long>(type: "bigint", nullable: false),
                behind = table.Column<long>(type: "bigint", nullable: false),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                lost = table.Column<long>(type: "bigint", nullable: false),
                lost_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                skipped = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_link_cursors", x => new { x.link_id, x.log });
                table.ForeignKey("fk_link_cursors_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "fed_sites",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                health = table.Column<string>(type: "text", nullable: true),
                health_set = table.Column<long>(type: "bigint", nullable: false),
                personal_days = table.Column<int>(type: "integer", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_sites", x => new { x.link_id, x.site_id });
                table.ForeignKey("fk_fed_sites_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "fed_alarms",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                personal = table.Column<bool>(type: "boolean", nullable: false),
                document = table.Column<string>(type: "text", nullable: false),
                log = table.Column<string>(type: "text", nullable: false),
                set_no = table.Column<long>(type: "bigint", nullable: false),
                open = table.Column<bool>(type: "boolean", nullable: false),
                held = table.Column<bool>(type: "boolean", nullable: false),
                left_sight = table.Column<bool>(type: "boolean", nullable: false),
                state = table.Column<short>(type: "smallint", nullable: false),
                priority = table.Column<int>(type: "integer", nullable: false),
                device_id = table.Column<Guid>(type: "uuid", nullable: true),
                raised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_alarms", x => new { x.link_id, x.id });
                table.ForeignKey("fk_fed_alarms_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "ix_fed_alarms_priority_raised_at", schema: "wp_federation", table: "fed_alarms", columns: new[] { "priority", "raised_at" }, filter: "open");
        migrationBuilder.CreateIndex(name: "ix_fed_alarms_raised_at", schema: "wp_federation", table: "fed_alarms", column: "raised_at");

        migrationBuilder.CreateTable(
            name: "fed_events",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                personal = table.Column<bool>(type: "boolean", nullable: false),
                document = table.Column<string>(type: "text", nullable: false),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                category = table.Column<short>(type: "smallint", nullable: false),
                severity = table.Column<short>(type: "smallint", nullable: false),
                device_id = table.Column<Guid>(type: "uuid", nullable: true),
                location_id = table.Column<Guid>(type: "uuid", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_events", x => new { x.link_id, x.id });
                table.ForeignKey("fk_fed_events_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "ix_fed_events_at_id", schema: "wp_federation", table: "fed_events", columns: new[] { "at", "id" });
        migrationBuilder.CreateIndex(name: "ix_fed_events_site_id_at", schema: "wp_federation", table: "fed_events", columns: new[] { "site_id", "at" });

        migrationBuilder.CreateTable(
            name: "fed_states",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                personal = table.Column<bool>(type: "boolean", nullable: false),
                document = table.Column<string>(type: "text", nullable: false),
                set_no = table.Column<long>(type: "bigint", nullable: false),
                overall = table.Column<short>(type: "smallint", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_states", x => new { x.link_id, x.id });
                table.ForeignKey("fk_fed_states_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "fed_devices",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                personal = table.Column<bool>(type: "boolean", nullable: false),
                document = table.Column<string>(type: "text", nullable: false),
                set_no = table.Column<long>(type: "bigint", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                type_id = table.Column<string>(type: "text", nullable: false),
                location_id = table.Column<Guid>(type: "uuid", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_devices", x => new { x.link_id, x.id });
                table.ForeignKey("fk_fed_devices_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "ix_fed_devices_site_id_location_id", schema: "wp_federation", table: "fed_devices", columns: new[] { "site_id", "location_id" });

        migrationBuilder.CreateTable(
            name: "fed_locations",
            schema: "wp_federation",
            columns: table => new
            {
                link_id = table.Column<Guid>(type: "uuid", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                site_id = table.Column<Guid>(type: "uuid", nullable: false),
                personal = table.Column<bool>(type: "boolean", nullable: false),
                document = table.Column<string>(type: "text", nullable: false),
                set_no = table.Column<long>(type: "bigint", nullable: false),
                parent_id = table.Column<Guid>(type: "uuid", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_fed_locations", x => new { x.link_id, x.id });
                table.ForeignKey("fk_fed_locations_links_link_id", x => x.link_id, principalSchema: "wp_federation", principalTable: "links", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "fed_locations", schema: "wp_federation");
        migrationBuilder.DropTable(name: "fed_devices", schema: "wp_federation");
        migrationBuilder.DropTable(name: "fed_states", schema: "wp_federation");
        migrationBuilder.DropTable(name: "fed_events", schema: "wp_federation");
        migrationBuilder.DropTable(name: "fed_alarms", schema: "wp_federation");
        migrationBuilder.DropTable(name: "fed_sites", schema: "wp_federation");
        migrationBuilder.DropTable(name: "link_cursors", schema: "wp_federation");
    }
}
