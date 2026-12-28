#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FileCleaning : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "purge_at", schema: "wp_files", table: "blobs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "unknown_since", schema: "wp_files", table: "blobs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.CreateIndex(name: "ix_blobs_purge_at", schema: "wp_files", table: "blobs", column: "purge_at", filter: "purge_at IS NOT NULL");
        migrationBuilder.CreateIndex(name: "ix_blobs_unknown_since", schema: "wp_files", table: "blobs", column: "unknown_since", filter: "unknown_since IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "unknown_since", schema: "wp_files", table: "blobs");
        migrationBuilder.DropColumn(name: "purge_at", schema: "wp_files", table: "blobs");
    }
}
