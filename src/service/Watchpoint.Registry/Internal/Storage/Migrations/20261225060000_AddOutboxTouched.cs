using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Registry.Internal.Storage.Migrations;

/// <summary>Everything a batch wrote, for the other nodes (REG §7.1); null: they read everything again.</summary>
internal sealed partial class AddOutboxTouched : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "touched",
            schema: "wp_registry",
            table: "outbox",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "touched", schema: "wp_registry", table: "outbox");
    }
}
