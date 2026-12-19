#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Licensing.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialLicensing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_licensing");

        migrationBuilder.CreateTable(
            name: "licences",
            schema: "wp_licensing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                licence_id = table.Column<string>(type: "text", nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                imported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                imported_by = table.Column<Guid>(type: "uuid", nullable: true),
                current = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_licences", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "clock_guard",
            schema: "wp_licensing",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                max_seen_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                signature = table.Column<string>(type: "text", nullable: false),
                signing_key = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_clock_guard", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "status_history",
            schema: "wp_licensing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                issues = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_status_history", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "mobile_sightings",
            schema: "wp_licensing",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mobile_sightings", x => x.user_id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_licences_current",
            schema: "wp_licensing",
            table: "licences",
            column: "current",
            filter: "current = true");

        migrationBuilder.CreateIndex(
            name: "ix_status_history_at",
            schema: "wp_licensing",
            table: "status_history",
            column: "at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "mobile_sightings", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "status_history", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "clock_guard", schema: "wp_licensing");
        migrationBuilder.DropTable(name: "licences", schema: "wp_licensing");
    }
}
