#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Video.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialVideo : Migration
{
    private static readonly string[] _byRequester = ["requester", "id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_video");

        migrationBuilder.CreateTable(
            name: "exports",
            schema: "wp_video",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                connection = table.Column<Guid>(type: "uuid", nullable: false),
                cameras = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                range_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                range_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                format = table.Column<string>(type: "text", nullable: false),
                requester = table.Column<Guid>(type: "uuid", nullable: false),
                client = table.Column<string>(type: "text", nullable: true),
                reason = table.Column<string>(type: "text", nullable: true),
                has_password = table.Column<bool>(type: "boolean", nullable: false),
                password_secret = table.Column<Guid>(type: "uuid", nullable: true),
                state = table.Column<int>(type: "integer", nullable: false),
                progress = table.Column<int>(type: "integer", nullable: false),
                requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                handle = table.Column<string>(type: "text", nullable: true),
                attempts = table.Column<int>(type: "integer", nullable: false),
                file = table.Column<Guid>(type: "uuid", nullable: true),
                name = table.Column<string>(type: "text", nullable: true),
                bytes = table.Column<long>(type: "bigint", nullable: true),
                sha256 = table.Column<string>(type: "text", nullable: true),
                error = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_exports", x => x.id);
            });
        migrationBuilder.CreateIndex(name: "ix_exports_requester_id", schema: "wp_video", table: "exports", columns: _byRequester);
        migrationBuilder.CreateIndex(name: "ix_exports_connection", schema: "wp_video", table: "exports", column: "connection", filter: "finished_at IS NULL OR password_secret IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "exports", schema: "wp_video");
}
