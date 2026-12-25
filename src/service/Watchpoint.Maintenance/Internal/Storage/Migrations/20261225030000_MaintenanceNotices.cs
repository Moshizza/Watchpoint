#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Maintenance.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class MaintenanceNotices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTimeOffset>(name: "last_notice_at", schema: "wp_maintenance", table: "periods", type: "timestamp with time zone", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "last_notice_at", schema: "wp_maintenance", table: "periods");
}
