using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scheduling.Internal.Storage;

/// <summary>PostgreSQL context of the scheduling module (owns the migrations).</summary>
internal sealed class SchedulingPostgresDbContext(DbContextOptions options, StorageContextInfo info) : SchedulingDbContext(options, info);

/// <summary>The tables of spec SCH §6.</summary>
[DbContext(typeof(SchedulingPostgresDbContext))]
[Migration("20261223000000_InitialScheduling")]
internal sealed class InitialSchedulingMigration : Migration
{
    private const string Schema = "wp_scheduling";
    private const string Timestamp = "timestamp(3) with time zone";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "calendars",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                name = table.Column<string>(type: "jsonb", nullable: false),
                time_zone = table.Column<string>(type: "text", nullable: true),
                weekly = table.Column<string>(type: "jsonb", nullable: false),
                exceptions = table.Column<string>(type: "jsonb", nullable: false),
                holiday_sets = table.Column<string>(type: "jsonb", nullable: false),
                valid_from = table.Column<DateOnly>(type: "date", nullable: true),
                valid_until = table.Column<DateOnly>(type: "date", nullable: true),
                row_version = table.Column<long>(type: "bigint", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: Timestamp, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: Timestamp, nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_calendars", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_calendars_key", schema: Schema, table: "calendars", column: "key", unique: true);
        migrationBuilder.CreateTable(
            name: "holiday_sets",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "jsonb", nullable: false),
                country_code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: true),
                holidays = table.Column<string>(type: "jsonb", nullable: false),
                row_version = table.Column<long>(type: "bigint", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: Timestamp, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: Timestamp, nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_holiday_sets", x => x.id));
        migrationBuilder.CreateTable(
            name: "trigger_state",
            schema: Schema,
            columns: table => new
            {
                owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                last_fired_at = table.Column<DateTimeOffset>(type: Timestamp, nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_trigger_state", x => new { x.owner, x.key }));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "calendars", schema: Schema);
        migrationBuilder.DropTable(name: "holiday_sets", schema: Schema);
        migrationBuilder.DropTable(name: "trigger_state", schema: Schema);
    }
}

/// <summary>The planned times that fired (spec SCH §5). For a trigger from before, everything up to its last fire time counts as fired.</summary>
[DbContext(typeof(SchedulingPostgresDbContext))]
[Migration("20261231000000_TriggerFiredTimes")]
internal sealed class TriggerFiredTimesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "fired", schema: "wp_scheduling", table: "trigger_state", type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb");
        migrationBuilder.AddColumn<string>(name: "definition", schema: "wp_scheduling", table: "trigger_state", type: "text", nullable: false, defaultValue: "");
        migrationBuilder.Sql("""
            UPDATE wp_scheduling.trigger_state
            SET fired = jsonb_build_array(jsonb_build_object('from', '0001-01-01T00:00:00+00:00', 'to', last_fired_at));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "fired", schema: "wp_scheduling", table: "trigger_state");
        migrationBuilder.DropColumn(name: "definition", schema: "wp_scheduling", table: "trigger_state");
    }
}
