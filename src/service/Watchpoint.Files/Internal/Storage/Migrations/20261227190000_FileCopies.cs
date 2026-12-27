#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FileCopies : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "stored_at", schema: "wp_files", table: "blobs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "wanted_at", schema: "wp_files", table: "blobs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.CreateIndex(name: "ix_blobs_wanted_at", schema: "wp_files", table: "blobs", column: "wanted_at", filter: "wanted_at IS NOT NULL");
        migrationBuilder.CreateIndex(name: "ix_files_created_at", schema: "wp_files", table: "files", column: "created_at");
        migrationBuilder.AddColumn<long>(name: "copies_missing", schema: "wp_files", table: "stores", type: "bigint", nullable: false, defaultValue: 0L);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "copies_missing", schema: "wp_files", table: "stores");
        migrationBuilder.DropIndex(name: "ix_files_created_at", schema: "wp_files", table: "files");
        migrationBuilder.DropColumn(name: "wanted_at", schema: "wp_files", table: "blobs");
        migrationBuilder.DropColumn(name: "stored_at", schema: "wp_files", table: "blobs");
    }
}
