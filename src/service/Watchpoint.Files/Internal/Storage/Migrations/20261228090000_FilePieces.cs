#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FilePieces : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "wanted_piece", schema: "wp_files", table: "blobs", type: "integer", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<bool>(name: "came_wrong", schema: "wp_files", table: "blobs", type: "boolean", nullable: false, defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "came_wrong", schema: "wp_files", table: "blobs");
        migrationBuilder.DropColumn(name: "wanted_piece", schema: "wp_files", table: "blobs");
    }
}
