#pragma warning disable IDE0005

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Notifications.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class UnreachedRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "unreached", schema: "wp_notifications", table: "requests", type: "text", nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_requests_unreached",
            schema: "wp_notifications",
            table: "requests",
            column: "created_at",
            filter: "unreached IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_requests_unreached", schema: "wp_notifications", table: "requests");
        migrationBuilder.DropColumn(name: "unreached", schema: "wp_notifications", table: "requests");
    }
}
