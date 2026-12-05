#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Rights.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class AddCopyOperations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "copy_operations",
            schema: "wp_rights",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                request = table.Column<string>(type: "jsonb", nullable: false),
                actor = table.Column<Guid>(type: "uuid", nullable: false),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                config_version = table.Column<long>(type: "bigint", nullable: false),
                applied = table.Column<string>(type: "jsonb", nullable: false),
                undone_by = table.Column<Guid>(type: "uuid", nullable: true),
                undo_of = table.Column<Guid>(type: "uuid", nullable: true),
                awaiting_draft = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_copy_operations", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_copy_operations_at",
            schema: "wp_rights",
            table: "copy_operations",
            column: "at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "copy_operations", schema: "wp_rights");
    }
}
