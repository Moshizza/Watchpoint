using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Internal;
using Watchpoint.Testing.Logging;
using Xunit;
using static Watchpoint.Storage.Tests.StorageTestHost;

namespace Watchpoint.Storage.Tests;

/// <summary>Direct writes of the configuration (spec STO §7.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "STO")]
public sealed class ConfigurationWriterTests : IDisposable
{
    private readonly FakeStorageProvider _provider = new();
    private readonly LogCollector _logs = new();
    private readonly SqliteConnection _database;
    private readonly ConfigurationRevisions _revisions;
    private readonly ConfigurationWriter _writer;
    private readonly FakePart _part = new();
    private int _runs;

    public ConfigurationWriterTests()
    {
        _database = new SqliteConnection(_provider.SqliteConnectionString);
        _database.Open();
        Sql("CREATE TABLE written (run int)");
        (_revisions, _writer) = Node(clustered: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _writer.Dispose();
        _revisions.Dispose();
        _database.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public async Task STO_U_034_A_direct_write_runs_again_when_another_node_wrote_since_its_check()
    {
        var reads = new List<int>();

        var result = await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) =>
        {
            reads.Add(_part.Reads);
            return RunAsync(write, meanwhile: _runs == 0, ct);
        }, Ct);

        result.Value.ShouldBe(2);
        reads.ShouldBe([1, 2], "up to date before each check");
        Written().ShouldBe([2], "the first attempt was rolled back");
        (await _revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct)).Dispose();
    }

    [Fact]
    public async Task STO_U_035_A_direct_write_that_is_overtaken_three_times_is_a_conflict()
    {
        var result = await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, meanwhile: true, ct), Ct);

        (result.Error.Kind, result.Error.Code).ShouldBe((ErrorKind.Conflict, CommonErrorCodes.VersionConflict));
        _runs.ShouldBe(3);
        Written().ShouldBeEmpty();
    }

    [Fact]
    public async Task STO_U_036_A_direct_write_is_refused_while_this_node_cannot_read_what_another_wrote()
    {
        _part.Fails = true;
        var refused = await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, false, ct), Ct);

        refused.Error.Code.Value.ShouldBe(StorageErrors.UnavailableCode);
        _runs.ShouldBe(0, "not even checked");

        // Nothing stays held.
        _part.Fails = false;
        (await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, false, ct), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task STO_U_037_What_a_direct_write_refuses_or_fails_with_is_not_written()
    {
        var refused = await _writer.WriteAsync<int>(ConfigurationParts.Alarms, async (write, ct) =>
        {
            _runs++;
            await InsertAsync(write, ct);
            return CommonErrors.VersionConflict("1", "2");
        }, Ct);
        refused.Error.Kind.ShouldBe(ErrorKind.PreconditionFailed);
        _runs.ShouldBe(1, "a refusal is an answer");

        // A failure is what it is, unless another node wrote: then the check has to see that first.
        async Task<Result<int>> FailAsync(IConfigurationWrite write, bool meanwhile)
        {
            _runs++;
            if (meanwhile)
            {
                _provider.Revisions.Raise(ConfigurationParts.Alarms);
            }

            await Task.CompletedTask;
            return _runs == 3 ? 3 : throw new InvalidOperationException("the key is taken");
        }

        _runs = 0;
        await Should.ThrowAsync<InvalidOperationException>(() => _writer.WriteAsync(ConfigurationParts.Alarms, (write, _) => FailAsync(write, meanwhile: false), Ct));
        _runs.ShouldBe(1);
        (await _writer.WriteAsync(ConfigurationParts.Alarms, (write, _) => FailAsync(write, meanwhile: true), Ct)).Value.ShouldBe(3);
        Written().ShouldBeEmpty();
    }

    [Fact]
    public async Task STO_U_045_A_direct_write_that_the_database_ended_is_an_answer_and_not_run_again()
    {
        var result = await _writer.WriteAsync<int>(ConfigurationParts.Alarms, async (write, ct) =>
        {
            _runs++;
            await InsertAsync(write, ct);
            throw new InvalidOperationException("the save failed", new FinalNameTests.StateException("40P01"));
        }, Ct);

        (result.Error.Kind, result.Error.Code.Value).ShouldBe((ErrorKind.Conflict, "storage.write.busy"));
        _runs.ShouldBe(1);
        Written().ShouldBeEmpty();
        _logs.WithEventId(1232).ShouldHaveSingleItem();

        // Nothing stays held.
        (await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, false, ct), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task STO_U_049_A_direct_write_whose_answer_to_the_commit_is_lost_is_not_run_again()
    {
        // The database commits, and its revision goes up; then the commit fails here, as with a lost connection.
        _provider.Revisions.AtTheCommit = transaction =>
        {
            _provider.Revisions.AtTheCommit = null;
            transaction.Commit();
            _provider.Revisions.Raise(ConfigurationParts.Alarms);
        };

        await Should.ThrowAsync<InvalidOperationException>(() => _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, false, ct), Ct));

        _runs.ShouldBe(1);
        Written().ShouldBe([1]);

        // Nothing stays held, and the next write reads what this one left.
        (await _writer.WriteAsync(ConfigurationParts.Alarms, (write, ct) => RunAsync(write, false, ct), Ct)).Value.ShouldBe(2);
    }

    [Theory]
    [InlineData("40001")]
    [InlineData("40P01")]
    public async Task STO_U_050_A_direct_write_that_the_database_ends_at_its_commit_is_busy_and_runs_again_only_when_the_part_has_moved(string state)
    {
        // The database says that nothing is written.
        _provider.CommitFailure = () => new FinalNameTests.StateException(state);
        (await _writer.WriteAsync(ConfigurationParts.Alarms, CommitAsync, Ct)).Error.Code.Value.ShouldBe("storage.write.busy");
        _runs.ShouldBe(1);

        // The other one was a node that wrote the part: the check has to see that.
        _provider.CommitFailure = () =>
        {
            _provider.CommitFailure = null;
            _provider.Revisions.Raise(ConfigurationParts.Alarms);
            return new FinalNameTests.StateException(state);
        };
        (await _writer.WriteAsync(ConfigurationParts.Alarms, CommitAsync, Ct)).Value.ShouldBe(3);

        async Task<Result<int>> CommitAsync(IConfigurationWrite write, CancellationToken ct)
        {
            _runs++;
            await write.CommitAsync(ct);
            return _runs;
        }
    }

    [Fact]
    public async Task STO_U_038_Direct_writes_of_a_part_take_turns_on_a_node_of_its_own_too()
    {
        var (revisions, writer) = Node(clustered: false);
        using (revisions)
        using (writer)
        {
            var inside = 0;
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => writer.WriteAsync(ConfigurationParts.Alarms, async (write, ct) =>
            {
                Interlocked.Increment(ref inside).ShouldBe(1);
                await Task.Yield();
                var result = await RunAsync(write, false, ct);
                Interlocked.Decrement(ref inside);
                return result;
            }, Ct)));

            results.ShouldAllBe(r => r.IsSuccess);
            Written().Count.ShouldBe(8);
            _part.Reads.ShouldBe(0, "nobody else writes");
        }
    }

    private (ConfigurationRevisions Revisions, ConfigurationWriter Writer) Node(bool clustered)
    {
        var connections = new StoreConnectionFactory(Holder(Settings(), true, _provider));
        var revisions = ConfigurationRevisionsTests.Node(connections, new FakeTimeProvider(), _logs, clustered, null, _part);
        return (revisions, new ConfigurationWriter(revisions, connections, Logger<ConfigurationWriter>(_logs)));
    }

    /// <summary>A write; <paramref name="meanwhile"/> another node writes the same part.</summary>
    private async Task<Result<int>> RunAsync(IConfigurationWrite write, bool meanwhile, CancellationToken ct)
    {
        _runs++;
        await InsertAsync(write, ct);
        if (meanwhile)
        {
            _provider.Revisions.Raise(ConfigurationParts.Alarms);
        }

        await write.CommitAsync(ct);
        return _runs;
    }

    private async Task InsertAsync(IConfigurationWrite write, CancellationToken ct)
    {
        await using var command = write.Connection.CreateCommand();
        command.Transaction = write.Transaction;
        command.CommandText = "INSERT INTO written VALUES (" + _runs.ToString(CultureInfo.InvariantCulture) + ")";
        await command.ExecuteNonQueryAsync(ct);
    }

    private List<int> Written()
    {
        using var command = _database.CreateCommand();
        command.CommandText = "SELECT run FROM written ORDER BY run";
        using var reader = command.ExecuteReader();
        var runs = new List<int>();
        while (reader.Read())
        {
            runs.Add(reader.GetInt32(0));
        }

        return runs;
    }

    private void Sql(string sql)
    {
        using var command = _database.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed class FakePart : IConfigurationPart
    {
        public bool Fails { get; set; }

        public int Reads { get; private set; }

        public string Part => ConfigurationParts.Alarms;

        public Task ReloadAsync(CancellationToken ct)
        {
            Reads++;
            return Fails ? Task.FromException(new InvalidOperationException("not readable")) : Task.CompletedTask;
        }
    }
}
