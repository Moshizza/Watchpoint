using Shouldly;
using Xunit;

namespace Watchpoint.Analyzers.Tests;

[Trait("layer", "U")]
[Trait("spec", "TST")]
public sealed class AnalyzerTests
{
    [Fact]
    public Task TST_U_009_WP0001_reports_default_Result() => AnalyzerHarness.VerifyAsync(
        new DefaultResultAnalyzer(),
        """
        using Watchpoint.Kernel.Results;
        public static class C
        {
            public static void M()
            {
                var a = [|default(Result<int>)|];
                var b = [|default(Result)|];
                Result<string> c = [|default|];
                var d = [|new Result<int>()|];
                var ok1 = Result.Success();
                var ok2 = new Result<int>(5);
                var ok3 = default(int);
            }
        }
        """);

    [Fact]
    public Task TST_U_010_WP0002_reports_a_badly_named_test() => AnalyzerHarness.VerifyAsync(
        new TestNamingAnalyzer(),
        """
        using Xunit;
        public class Tests
        {
            [Fact] public void [|Works|]() { }
            [Theory] public void [|REG_012_Missing_layer|]() { }
            [Fact] public void [|reg_U_001_lowercase|]() { }
            [Fact] public void REG_U_001_Works() { }
            [Theory] public void PIP_I_003_Replays() { }
            [Fact] public void X_API_REG_C_001_Contract() { }
            public void Helper() { }
        }
        """,
        testCode: true);

    [Fact]
    public Task TST_U_011_WP0003_reports_DateTime_UtcNow() => AnalyzerHarness.VerifyAsync(
        new WallClockAnalyzer(),
        """
        using System;
        using System.Diagnostics;
        public static class C
        {
            public static void M(TimeProvider time)
            {
                var a = [|DateTime.UtcNow|];
                var b = [|DateTime.Now|];
                var c = [|DateTimeOffset.UtcNow|];
                var d = [|DateTimeOffset.Now|];
                var e = [|Stopwatch.StartNew()|];
                var ok = time.GetUtcNow();
                var ok2 = DateTime.MinValue;
            }
        }
        """);

    [Fact]
    public async Task TST_U_011_WP0003_is_not_reported_in_test_code()
    {
        var diagnostics = await AnalyzerHarness.GetDiagnosticsAsync(
            new WallClockAnalyzer(),
            "public static class C { public static System.DateTime M() => System.DateTime.UtcNow; }",
            testCode: true);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task TST_U_011_WP0003_code_fix_uses_the_TimeProvider_in_scope()
    {
        var fixedSource = await AnalyzerHarness.ApplyFixAsync(
            new WallClockAnalyzer(),
            new WallClockCodeFixProvider(),
            """
            using System;
            public sealed class Clocked(TimeProvider time)
            {
                public DateTimeOffset A() => DateTimeOffset.UtcNow;
                public DateTime B() => DateTime.UtcNow;
                public DateTimeOffset C() => DateTimeOffset.Now;
                public static DateTime D() => DateTime.Now;
            }
            """);

        fixedSource.ShouldBe(
            """
            using System;
            public sealed class Clocked(TimeProvider time)
            {
                public DateTimeOffset A() => time.GetUtcNow();
                public DateTime B() => time.GetUtcNow().UtcDateTime;
                public DateTimeOffset C() => time.GetLocalNow();
                public static DateTime D() => TimeProvider.System.GetLocalNow().DateTime;
            }
            """);
    }

    [Fact]
    public Task TST_U_012_WP0004_reports_Result() => AnalyzerHarness.VerifyAsync(
        new BlockingWaitAnalyzer(),
        """
        using System.Threading.Tasks;
        public static class C
        {
            public static async Task M(Task<int> t, Task u, ValueTask<int> v)
            {
                var a = [|t.Result|];
                [|u.Wait()|];
                [|u.GetAwaiter().GetResult()|];
                var b = [|t.ConfigureAwait(false).GetAwaiter().GetResult()|];
                var c = [|v.Result|];
                var ok = await t;
                Task.WaitAll();
            }

            public static void Main() => Task.CompletedTask.GetAwaiter().GetResult();
        }
        """);

    private const string DatabaseStubs = """
        namespace Microsoft.EntityFrameworkCore
        {
            public class DbSet<T> : System.Linq.EnumerableQuery<T> { public DbSet() : base(new T[0]) { } public T Find(object id) => default; public System.Threading.Tasks.Task<T> FindAsync(object id) => null; public void Add(T t) { } public System.Threading.Tasks.Task AddAsync(T t) => null; }
            public class DbContext : System.IDisposable { public void Dispose() { } public virtual int SaveChanges() => 0; public virtual System.Threading.Tasks.Task<int> SaveChangesAsync() => null; }
            public static class RelationalExtensions { public static void Migrate(this DbContext db) { } public static System.Threading.Tasks.Task MigrateAsync(this DbContext db) => null; }
        }
        namespace Microsoft.Data.Sqlite
        {
            public class SqliteConnection : System.Data.Common.DbConnection
            {
                public override string ConnectionString { get; set; } public override string Database => ""; public override string DataSource => ""; public override string ServerVersion => "";
                public override System.Data.ConnectionState State => default; public override void ChangeDatabase(string name) { } public override void Close() { } public override void Open() { }
                protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel level) => null; protected override System.Data.Common.DbCommand CreateDbCommand() => null;
            }
        }
        """;

    [Fact]
    public Task TST_U_015_WP0006_reports_synchronous_database_access() => AnalyzerHarness.VerifyAsync(
        new SyncDatabaseAccessAnalyzer(),
        """
        using System.Collections.Generic;
        using System.Data.Common;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        public class Db : DbContext
        {
            public DbSet<string> Names = new();
            public override int SaveChanges() => base.SaveChanges();
        }
        public static class C
        {
            public static async Task M(Db db, DbConnection connection, DbCommand command, DbDataSource source, Microsoft.Data.Sqlite.SqliteConnection file, List<string> memory)
            {
                [|db.SaveChanges()|];
                [|db.Migrate()|];
                [|db.Names.Find(1)|];
                [|db.Names.Where(n => n != "").ToList()|];
                [|db.Names.FirstOrDefault()|];
                [|db.Names.AsEnumerable()|].Where(n => n != "").ToList();
                foreach (var n in [|db.Names|]) { }
                [|connection.Open()|];
                [|source.OpenConnection()|];
                using var reader = [|command.ExecuteReader()|];
                [|command.ExecuteNonQuery()|];

                db.Names.Add("a");
                await db.SaveChangesAsync();
                await connection.OpenAsync();
                var nested = db.Names.Where(n => db.Names.Any(o => o == n));
                file.Open();
                memory.Where(n => n != "").ToList();
                foreach (var n in memory) { }
            }
        }
        """ + DatabaseStubs);

    [Fact]
    public async Task TST_U_015_WP0006_does_not_apply_to_tests() =>
        (await AnalyzerHarness.GetDiagnosticsAsync(
            new SyncDatabaseAccessAnalyzer(), "public static class C { public static void M(System.Data.Common.DbConnection c) => c.Open(); }", testCode: true)).ShouldBeEmpty();

    [Fact]
    public Task TST_U_025_WP0008_reports_writes_of_the_driver_that_nobody_asks_about() => AnalyzerHarness.VerifyAsync(
        new UnconfirmedWriteAnalyzer(),
        """
        using System.Data.Common;
        using System.Threading.Tasks;
        namespace Npgsql
        {
            public class NpgsqlDataSource { public Task OpenConnectionAsync() => Task.CompletedTask; public Task OpenAsync() => Task.CompletedTask; }
            public class NpgsqlCommand { public Task<int> ExecuteNonQueryAsync() => Task.FromResult(1); public Task<object> ExecuteScalarAsync() => null; }
            public class NpgsqlBatch { public Task<int> ExecuteNonQueryAsync() => Task.FromResult(1); }
            public abstract class NpgsqlTransaction : DbTransaction { }
        }
        namespace Microsoft.EntityFrameworkCore.Storage { public interface IDbContextTransaction { Task CommitAsync(); } }
        public static class C
        {
            public static async Task M(Npgsql.NpgsqlDataSource source, Npgsql.NpgsqlCommand command, Npgsql.NpgsqlBatch batch, Npgsql.NpgsqlTransaction own, DbTransaction transaction,
                Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction ef)
            {
                await [|transaction.CommitAsync()|];
                await [|own.CommitAsync()|];
                await [|command.ExecuteNonQueryAsync()|];
                await [|batch.ExecuteNonQueryAsync()|];
                await [|source.OpenConnectionAsync()|];

                await source.OpenAsync();
                await command.ExecuteScalarAsync();
                await transaction.RollbackAsync();
                await ef.CommitAsync();
            }
        }
        """);

    [Fact]
    public async Task TST_U_025_WP0008_does_not_apply_to_tests() =>
        (await AnalyzerHarness.GetDiagnosticsAsync(
            new UnconfirmedWriteAnalyzer(), "public static class C { public static object M(System.Data.Common.DbTransaction t) => t.CommitAsync(); }", testCode: true)).ShouldBeEmpty();

    [Fact]
    public Task TST_U_013_WP0005_reports_Thread_Sleep_in_a_test_project() => AnalyzerHarness.VerifyAsync(
        new SleepInTestsAnalyzer(),
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        public static class C
        {
            public static async Task M(TimeProvider time, CancellationToken ct)
            {
                [|Thread.Sleep(10)|];
                await [|Task.Delay(10)|];
                await [|Task.Delay(TimeSpan.FromSeconds(1), ct)|];
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
            }
        }
        """,
        testCode: true);

    [Fact]
    public async Task TST_U_013_WP0005_is_not_reported_outside_test_projects()
    {
        var diagnostics = await AnalyzerHarness.GetDiagnosticsAsync(
            new SleepInTestsAnalyzer(),
            "public static class C { public static void M() => System.Threading.Thread.Sleep(1); }",
            testCode: false);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public Task TST_U_024_WP0007_reports_a_time_made_into_text_in_an_error_or_a_message() => AnalyzerHarness.VerifyAsync(
        new TimeAsTextAnalyzer(),
        """
        using System;
        using System.Collections.Generic;
        using Watchpoint.Kernel.Results;
        using Watchpoint.Kernel.Text;
        namespace Watchpoint.Kernel.Results
        {
            public sealed record Error
            {
                public string? DeveloperDetail { get; init; }
                public static Error Conflict(string code, params (string Key, object? Value)[] args) => new Error();
                public static Error Internal(string developerDetail) => new Error();
                public Error WithArg(string key, object? value) => this;
            }
            public sealed record FieldError { public static FieldError Create(string path, string code, params (string Key, object? Value)[] args) => new FieldError(); }
        }
        namespace Watchpoint.Kernel.Text
        {
            public sealed record Message(string Key, IReadOnlyDictionary<string, object?> Args)
            {
                public static Message Of(string key, params (string Name, object? Value)[] args) => new Message(key, new Dictionary<string, object?>());
            }
        }
        public static class C
        {
            private static Message Says(string key, params (string Name, object? Value)[] args) => Message.Of(key, args);
            private static void Record(string key, params (string Name, object? Value)[] args) { }
            public static void M(DateTimeOffset at, DateTimeOffset? maybe, DateTime old, DateOnly day, int count)
            {
                var a = Error.Conflict("x.y", ("at", [|at.ToString("o")|]), ("count", count.ToString()));
                var b = Error.Conflict("x.y", ("at", maybe?[|.ToString("O")|]));
                var c = Error.Conflict("x.y", ("at", $"since [|{old}|]"));
                var d = Error.Conflict("x.y").WithArg("at", [|at.UtcDateTime.ToString("s")|]);
                var e = FieldError.Create("/a", "x.y", ("min", [|at.ToString()|]));
                var f = Message.Of("x.y", ("at", [|at.ToString()|]));
                var g = new Message("x.y", new Dictionary<string, object?> { ["at"] = [|at.ToString("o")|] });
                var h = Says("x.y", ("at", [|at.ToString("o")|]));
                var ok = Error.Conflict("x.y", ("at", at), ("maybe", maybe), ("day", day.ToString("o")));
                var log = Error.Internal($"at {at}") with { DeveloperDetail = at.ToString("o") };
                Record("x.y", ("at", at.ToString("o")));
            }
        }
        """);
}
