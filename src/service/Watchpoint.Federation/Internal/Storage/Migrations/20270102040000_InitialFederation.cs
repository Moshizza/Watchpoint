#pragma warning disable IDE0005
#pragma warning disable CA1861

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Federation.Internal.Storage.Migrations;

/// <inheritdoc />
internal sealed partial class InitialFederation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "wp_federation");

        migrationBuilder.CreateTable(
            name: "links",
            schema: "wp_federation",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                role = table.Column<short>(type: "smallint", nullable: false),
                status = table.Column<short>(type: "smallint", nullable: false),
                dials = table.Column<bool>(type: "boolean", nullable: false),
                addresses = table.Column<string>(type: "jsonb", nullable: false),
                peer_site_id = table.Column<Guid>(type: "uuid", nullable: true),
                peer_name = table.Column<string>(type: "text", nullable: true),
                peer_ca = table.Column<byte[]>(type: "bytea", nullable: true),
                identity_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                secret_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                invitation_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                paired_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                row_version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_links", x => x.id));

        migrationBuilder.CreateIndex(
            name: "ix_links_peer_site_id",
            schema: "wp_federation",
            table: "links",
            column: "peer_site_id",
            unique: true,
            filter: "peer_site_id IS NOT NULL AND revoked_at IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "links", schema: "wp_federation");
}
