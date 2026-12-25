#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class GsmModems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "modems",
        schema: "wp_notifications",
        columns: table => new
        {
            instance = table.Column<string>(type: "text", nullable: false),
            holder = table.Column<Guid>(type: "uuid", nullable: true),
            held_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            status = table.Column<string>(type: "text", nullable: true),
            signal = table.Column<int>(type: "integer", nullable: true),
            tried_pin = table.Column<Guid>(type: "uuid", nullable: true),
        },
        constraints: table => table.PrimaryKey("pk_modems", x => x.instance));

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "modems", schema: "wp_notifications");
}
