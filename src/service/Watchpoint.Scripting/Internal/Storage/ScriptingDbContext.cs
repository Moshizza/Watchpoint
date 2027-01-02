using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>A published object of scripting.</summary>
internal abstract class PublishedRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public long Version { get; set; }
}

/// <summary>Row of <c>wp_scripting.http_endpoints</c> (spec SCR §9): an address that scripts may send requests to.</summary>
internal sealed class EndpointRecord : PublishedRecord;

/// <summary>Row of <c>wp_scripting.scripts</c> (spec SCR §13): a published script.</summary>
internal sealed class ScriptRecord : PublishedRecord
{
    /// <summary>When this version was published. An id that was deleted and comes back counts its versions from 1 again: this tells them apart.</summary>
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>Row of <c>wp_scripting.kv</c> (spec SCR §8): a value that a script keeps.</summary>
internal sealed class StoredValue
{
    public Guid ScriptId { get; set; }

    public string Key { get; set; } = string.Empty;

    /// <summary>The JSON as the script gave it: text, because <c>jsonb</c> refuses a NUL in a string and changes the order.</summary>
    public string Value { get; set; } = "null";

    public int Bytes { get; set; }
}

/// <summary>Row of <c>wp_scripting.storage</c>: what a script keeps, all together. Writers of one script take turns on it.</summary>
internal sealed class StorageUse
{
    public Guid ScriptId { get; set; }

    public long Bytes { get; set; }

    /// <summary>When the script was deleted: what it kept stays for a while, for a publish that brings it back.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>Row of <c>wp_scripting.hook_calls</c> (spec SCR §8): a signed request to a webhook that started a handler.</summary>
internal sealed class HookCallRecord
{
    public Guid ScriptId { get; set; }

    public string Hook { get; set; } = string.Empty;

    public string CallId { get; set; } = string.Empty;

    /// <summary>How long the same request is known.</summary>
    public DateTimeOffset Until { get; set; }

    /// <summary>What was answered, once the handler has ended or its time is over.</summary>
    public string? Answer { get; set; }
}

/// <summary>The scripts, in the configuration store so that a publish writes them in its transaction (CFG §7.1).</summary>
internal class ScriptingDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Scripting";

    public DbSet<ScriptRecord> Scripts => Set<ScriptRecord>();

    public DbSet<EndpointRecord> Endpoints => Set<EndpointRecord>();

    public DbSet<StoredValue> Values => Set<StoredValue>();

    public DbSet<StorageUse> Uses => Set<StorageUse>();

    public DbSet<HookCallRecord> HookCalls => Set<HookCallRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var script = modelBuilder.Entity<ScriptRecord>();
        script.ToTable("scripts");
        script.HasKey(s => s.Id);
        script.Property(s => s.Id).ValueGeneratedNever();
        script.HasIndex(s => s.Key).IsUnique();
        var endpoint = modelBuilder.Entity<EndpointRecord>();
        endpoint.ToTable("http_endpoints");
        endpoint.HasKey(s => s.Id);
        endpoint.Property(s => s.Id).ValueGeneratedNever();
        endpoint.HasIndex(s => s.Key).IsUnique();
        var value = modelBuilder.Entity<StoredValue>();
        value.ToTable("kv");
        value.HasKey(v => new { v.ScriptId, v.Key });
        var use = modelBuilder.Entity<StorageUse>();
        use.ToTable("storage");
        use.HasKey(u => u.ScriptId);
        use.Property(u => u.ScriptId).ValueGeneratedNever();
        var call = modelBuilder.Entity<HookCallRecord>();
        call.ToTable("hook_calls");
        call.HasKey(c => new { c.ScriptId, c.Hook, c.CallId });
        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            script.Property(s => s.Document).HasColumnType("jsonb");
            endpoint.Property(s => s.Document).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the scripts (owns the migrations).</summary>
internal sealed class ScriptingPostgresDbContext(DbContextOptions options, StorageContextInfo info) : ScriptingDbContext(options, info);

/// <summary>Creates the table of the published scripts.</summary>
[DbContext(typeof(ScriptingPostgresDbContext))]
[Migration("20270101160000_InitialScripting")]
internal sealed class InitialScriptingMigration : Migration
{
    private const string Schema = "wp_scripting";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "scripts",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_scripts", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_scripts_key", schema: Schema, table: "scripts", column: "key", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "scripts", schema: Schema);
}

/// <summary>Creates the tables of what scripts keep (SCR §8).</summary>
[DbContext(typeof(ScriptingPostgresDbContext))]
[Migration("20270101170000_ScriptStorage")]
internal sealed class ScriptStorageMigration : Migration
{
    private const string Schema = "wp_scripting";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "storage",
            schema: Schema,
            columns: table => new
            {
                script_id = table.Column<Guid>(type: "uuid", nullable: false),
                bytes = table.Column<long>(type: "bigint", nullable: false),
                deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_storage", x => x.script_id));

        // The order of the bytes: the same on every server, whatever its language.
        migrationBuilder.CreateTable(
            name: "kv",
            schema: Schema,
            columns: table => new
            {
                script_id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false, collation: "C"),
                value = table.Column<string>(type: "text", nullable: false),
                bytes = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_kv", x => new { x.script_id, x.key });
                table.ForeignKey("fk_kv_storage", x => x.script_id, principalSchema: Schema, principalTable: "storage", principalColumn: "script_id", onDelete: ReferentialAction.Cascade);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "kv", schema: Schema);
        migrationBuilder.DropTable(name: "storage", schema: Schema);
    }
}

/// <summary>Creates the table of the addresses that scripts may send requests to (SCR §9).</summary>
[DbContext(typeof(ScriptingPostgresDbContext))]
[Migration("20270101180000_ScriptHttpEndpoints")]
internal sealed class ScriptHttpEndpointsMigration : Migration
{
    private const string Schema = "wp_scripting";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "http_endpoints",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_http_endpoints", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_http_endpoints_key", schema: Schema, table: "http_endpoints", column: "key", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "http_endpoints", schema: Schema);
}

/// <summary>Creates the table of the requests to webhooks (SCR §8).</summary>
[DbContext(typeof(ScriptingPostgresDbContext))]
[Migration("20270102030000_ScriptHookCalls")]
internal sealed class ScriptHookCallsMigration : Migration
{
    private const string Schema = "wp_scripting";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "hook_calls",
        schema: Schema,
        columns: table => new
        {
            script_id = table.Column<Guid>(type: "uuid", nullable: false),
            hook = table.Column<string>(type: "text", nullable: false),
            call_id = table.Column<string>(type: "text", nullable: false),
            until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            answer = table.Column<string>(type: "text", nullable: true),
        },
        constraints: table => table.PrimaryKey("pk_hook_calls", x => new { x.script_id, x.hook, x.call_id }));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "hook_calls", schema: Schema);
}
