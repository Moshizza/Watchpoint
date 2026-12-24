#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialFiles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_files");

        migrationBuilder.CreateTable(
            name: "files",
            schema: "wp_files",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                content_type = table.Column<string>(type: "text", nullable: false),
                size = table.Column<long>(type: "bigint", nullable: false),
                sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                category = table.Column<string>(type: "text", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: true),
                created_by_module = table.Column<string>(type: "text", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                metadata = table.Column<string>(type: "jsonb", nullable: false),
                state = table.Column<short>(type: "smallint", nullable: false),
                deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                node_id = table.Column<Guid>(type: "uuid", nullable: false),
                revision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_files", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "file_refs",
            schema: "wp_files",
            columns: table => new
            {
                file_id = table.Column<Guid>(type: "uuid", nullable: false),
                owner_module = table.Column<string>(type: "text", nullable: false),
                entity_type = table.Column<string>(type: "text", nullable: false),
                entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                role = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_file_refs", x => new { x.file_id, x.owner_module, x.entity_type, x.entity_id, x.role });
            });

        migrationBuilder.CreateTable(
            name: "blobs",
            schema: "wp_files",
            columns: table => new
            {
                node_id = table.Column<Guid>(type: "uuid", nullable: false),
                sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                revision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_blobs", x => new { x.node_id, x.sha256 });
            });

        migrationBuilder.CreateTable(
            name: "category_usage",
            schema: "wp_files",
            columns: table => new
            {
                category = table.Column<string>(type: "text", nullable: false),
                revision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_category_usage", x => x.category);
            });

        migrationBuilder.CreateIndex(name: "ix_files_sha256", schema: "wp_files", table: "files", column: "sha256");
        migrationBuilder.CreateIndex(name: "ix_files_category_created_at", schema: "wp_files", table: "files", columns: new[] { "category", "created_at" });
        migrationBuilder.CreateIndex(name: "ix_files_expires_at", schema: "wp_files", table: "files", column: "expires_at");
        migrationBuilder.CreateIndex(name: "ix_file_refs_owner_module_entity_type_entity_id", schema: "wp_files", table: "file_refs",
            columns: new[] { "owner_module", "entity_type", "entity_id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "category_usage", schema: "wp_files");
        migrationBuilder.DropTable(name: "blobs", schema: "wp_files");
        migrationBuilder.DropTable(name: "file_refs", schema: "wp_files");
        migrationBuilder.DropTable(name: "files", schema: "wp_files");
    }
}
