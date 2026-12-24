#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Files.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class FileUploads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "upload_sessions",
            schema: "wp_files",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                category = table.Column<string>(type: "text", nullable: false),
                content_type = table.Column<string>(type: "text", nullable: true),
                size = table.Column<long>(type: "bigint", nullable: false),
                sha256 = table.Column<string>(type: "text", nullable: true),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                received = table.Column<string>(type: "jsonb", nullable: false),
                target = table.Column<string>(type: "jsonb", nullable: true),
                completing = table.Column<bool>(type: "boolean", nullable: false),
                file_id = table.Column<Guid>(type: "uuid", nullable: true),
                node_id = table.Column<Guid>(type: "uuid", nullable: false),
                revision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_upload_sessions", x => x.id);
            });

        migrationBuilder.CreateIndex(name: "ix_upload_sessions_category", schema: "wp_files", table: "upload_sessions", column: "category");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "upload_sessions", schema: "wp_files");
}
