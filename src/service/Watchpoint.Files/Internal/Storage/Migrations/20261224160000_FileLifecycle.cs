#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FileLifecycle : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "released_at", schema: "wp_files", table: "files", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<bool>(name: "integrity_failed", schema: "wp_files", table: "files", type: "boolean", nullable: false, defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "released_at", schema: "wp_files", table: "files");
        migrationBuilder.DropColumn(name: "integrity_failed", schema: "wp_files", table: "files");
    }
}
