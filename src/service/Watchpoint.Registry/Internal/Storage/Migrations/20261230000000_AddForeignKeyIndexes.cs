using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>
/// Indexes for the references to a device (#883): without them PostgreSQL reads the whole table once for each device that is deleted, to see whether
/// another one or a link names it.
/// </summary>
internal sealed partial class AddForeignKeyIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(name: "ix_devices_parent_id", schema: "wp_registry", table: "devices", column: "parent_id");
        migrationBuilder.CreateIndex(name: "ix_device_links_from_id", schema: "wp_registry", table: "device_links", column: "from_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_device_links_from_id", schema: "wp_registry", table: "device_links");
        migrationBuilder.DropIndex(name: "ix_devices_parent_id", schema: "wp_registry", table: "devices");
    }
}
