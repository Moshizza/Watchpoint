#pragma warning disable IDE0005

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Reports.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialReports : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_reports");

        migrationBuilder.CreateTable(
            name: "templates",
            schema: "wp_reports",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_templates", x => x.id);
            });

        // Checked at the end of the publish: a draft may give the key of one template to another.
        migrationBuilder.Sql("ALTER TABLE wp_reports.templates ADD CONSTRAINT uq_templates_key UNIQUE (key) DEFERRABLE INITIALLY DEFERRED;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "templates", schema: "wp_reports");
}
