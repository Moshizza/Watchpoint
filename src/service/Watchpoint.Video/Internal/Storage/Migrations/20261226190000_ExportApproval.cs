#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Video.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class ExportApproval : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(name: "approver", schema: "wp_video", table: "exports", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<string>(name: "decision_reason", schema: "wp_video", table: "exports", type: "text", nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "approver", schema: "wp_video", table: "exports");
        migrationBuilder.DropColumn(name: "decision_reason", schema: "wp_video", table: "exports");
    }
}
