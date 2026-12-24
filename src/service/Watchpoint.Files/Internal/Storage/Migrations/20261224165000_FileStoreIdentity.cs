#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FileStoreIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "stores",
        schema: "wp_files",
        columns: table => new
        {
            node_id = table.Column<Guid>(type: "uuid", nullable: false),
            store_id = table.Column<Guid>(type: "uuid", nullable: false)
        },
        constraints: table =>
        {
            table.PrimaryKey("pk_stores", x => x.node_id);
        });

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "stores", schema: "wp_files");
}
