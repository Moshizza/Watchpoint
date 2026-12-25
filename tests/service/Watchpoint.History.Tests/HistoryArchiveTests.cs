using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Parquet;
using Parquet.Schema;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Archive;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Retention;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>The archive files and the pass that writes them (spec HIS §11, T5.02).</summary>
[Trait("layer", "U")]
[Trait("spec", "HIS")]
public sealed class HistoryArchiveTests : IDisposable
{
    private static readonly HistoryArchiveTable _all = new(
        "all",
        [
            new("time", HistoryArchiveType.Time), new("id", HistoryArchiveType.Uuid), new("whole", HistoryArchiveType.Whole),
            new("number", HistoryArchiveType.Number), new("flag", HistoryArchiveType.Boolean), new("text", HistoryArchiveType.Text),
        ],
        "id",
        null);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-archive-");
    private readonly HistoryHarness _h;
    private readonly ILoggerFactory _loggers;
    private readonly HistoryPassLog _passes;

    public HistoryArchiveTests()
    {
        _h = new HistoryHarness(new HistorySettings { ArchivePath = _root.FullName, PrivacyRestMax = TimeSpan.Zero, ArchiveBatchSize = 2 });
        _loggers = LoggerFactory.Create(b => b.AddProvider(_h.Logs));
        _passes = new HistoryPassLog(_h.Settings, _h.Time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeArchiveStore Store => _h.Store.ArchiveStore;

    private DateOnly Old => DateOnly.FromDateTime(_h.Time.GetUtcNow().UtcDateTime.AddDays(-1100));

    public void Dispose()
    {
        _loggers.Dispose();
        _h.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task HIS_U_072_The_newest_state_of_a_row_is_that_of_the_newer_generation_also_next_to_older_files()
    {
        HistoryArchiveColumn[] before = [new("id", HistoryArchiveType.Uuid), new("seq", HistoryArchiveType.Whole)];
        var old = new HistoryArchiveTable("alarms", before, "id", "seq");
        var now = new HistoryArchiveTable("alarms", [.. before, new("generation", HistoryArchiveType.Whole) { Added = true }], "id", "seq")
        {
            Generation = "generation",
        };
        var id = Guid.NewGuid();
        var day = new DateOnly(2026, 11, 3);
        await Folder().WriteAsync(old, day, 1, Rows(new HistoryArchiveRows(1, [new Guid?[] { id }, new long?[] { 100 }])), Ct);
        (await Folder().KnownAsync(now, day, Ct))[id].ShouldBe((0L, 100L), "a file without the column is read, as generation 0");

        await Folder().WriteAsync(now, day, 2, Rows(new HistoryArchiveRows(1, [new Guid?[] { id }, new long?[] { 5 }, new long?[] { 1 }])), Ct);

        (await Folder().KnownAsync(now, day, Ct))[id].ShouldBe((1L, 5L));
    }

    [Fact]
    public async Task HIS_U_041_A_file_has_its_path_says_UTC_and_gives_every_value_back()
    {
        var time = new DateTime(2026, 11, 3, 23, 59, 59, DateTimeKind.Utc).AddTicks(1234560);
        var rows = new HistoryArchiveRows(
            3,
            [
                new DateTime?[] { time, null, DateTime.UnixEpoch.AddDays(-9000) }, new Guid?[] { Guid.NewGuid(), Guid.Empty, null }, new long?[] { long.MinValue, null, 0 },
                new double?[] { 0.1, double.MaxValue, null }, new bool?[] { false, null, true }, new string?[] { "", null, "é \"x\"\n漢" },
            ]);

        var file = await Folder().WriteAsync(_all, new DateOnly(2026, 11, 3), 1, Rows(rows), Ct);

        file.Path.ShouldBe("all/2026/11/03.parquet");
        file.Rows.ShouldBe(3);
        await using var stream = File.OpenRead(Path.Combine(_root.FullName, "all", "2026", "11", "03.parquet"));
        file.Bytes.ShouldBe(stream.Length);
        var back = await new ParquetArchiveFormat().ReadAsync(stream, _all.Columns, Ct).SingleAsync(Ct);
        for (var i = 0; i < rows.Columns.Count; i++)
        {
            back.Columns[i].ShouldBe(rows.Columns[i]);
        }

        stream.Position = 0;
        await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: Ct);
        reader.CustomMetadata["watchpoint.timezone"].ShouldBe("UTC");
        reader.CustomMetadata["watchpoint.day"].ShouldBe("2026-11-03");
        reader.Schema.GetDataFields()[0].ShouldBeOfType<DateTimeDataField>().IsAdjustedToUTC.ShouldBeTrue();
        (await Folder().WriteAsync(_all, new DateOnly(2026, 11, 3), 2, Rows(rows), Ct)).Path.ShouldBe("all/2026/11/03.2.parquet");
    }

    [Theory]
    [InlineData("value")]
    [InlineData("missing row")]
    [InlineData("empty for missing")]
    public async Task HIS_U_042_A_file_that_reads_back_differently_gets_no_name_and_nothing_is_dropped(string fault)
    {
        Store.Days[Old] = [(Guid.NewGuid(), 1, "a"), (Guid.NewGuid(), 2, null)];

        (await Archiver(new FaultyFormat(fault)).TickAsync(Ct)).ShouldBeFalse();

        Store.Days[Old].Count.ShouldBe(2);
        Store.Notes[Old].Files.ShouldBeEmpty();
        Files().ShouldBeEmpty();
        _h.Logs.Entries.ShouldContain(e => e.EventId == 3221 && e.RenderedMessage.Contains("verification", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HIS_U_043_A_failure_keeps_the_rows_and_says_how_many_days_wait_since_when()
    {
        Store.Days[Old] = [(Guid.NewGuid(), 1, "a")];
        Store.Days[Old.AddDays(1)] = [(Guid.NewGuid(), 1, "b")];
        var archiver = Archiver(new FaultyFormat("full disk"));

        (await archiver.TickAsync(Ct)).ShouldBeFalse();
        _h.Time.Advance(TimeSpan.FromDays(3));
        (await archiver.TickAsync(Ct)).ShouldBeFalse();

        var pass = _passes.Snapshot().Single(p => p.Kind == HistoryJobKind.Archive);
        pass.WaitingDays.ShouldBe(2);
        pass.ConsecutiveFailures.ShouldBe(2);
        pass.Error.ShouldBe(nameof(IOException));
        pass.Late.ShouldBe(TimeSpan.FromDays(3));
        Store.Days.Count.ShouldBe(2);

        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        pass = _passes.Snapshot().Single(p => p.Kind == HistoryJobKind.Archive);
        (pass.WaitingDays, pass.Late, pass.ConsecutiveFailures).ShouldBe((0, null, 0));
        Files().Count.ShouldBe(2);
    }

    [Fact]
    public async Task HIS_U_044_A_folder_that_is_missing_empty_or_of_another_archive_gets_nothing_and_loses_nothing()
    {
        Store.Days[Old] = [(Guid.NewGuid(), 1, "a")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        var marker = Path.Combine(_root.FullName, ArchiveFolder.Marker);
        (await File.ReadAllTextAsync(marker, Ct)).ShouldBe(Store.Target!.Value.ToString());
        var day = Old.AddDays(1);
        Store.Days[day] = [(Guid.NewGuid(), 1, "b")];

        // The share is not mounted: the folder below it is empty.
        File.Move(marker, marker + ".away");
        await FailsAsync("marker_missing");
        await File.WriteAllTextAsync(marker, Guid.NewGuid().ToString(), Ct);
        await FailsAsync("other_archive");
        await File.WriteAllTextAsync(marker, "?", Ct);
        await FailsAsync("marker_unreadable");
        var missing = new HistoryArchiver(
            _h.Store, _h.Settings with { ArchivePath = Path.Combine(_root.FullName, "none") }, _h.Time, _passes, _loggers.CreateLogger<HistoryArchiver>());
        (await missing.TickAsync(Ct)).ShouldBeFalse();
        Directory.Exists(Path.Combine(_root.FullName, "none")).ShouldBeFalse();

        // Personal data of waiting rows does not wait for the folder.
        Store.Prepared.ShouldBeTrue();
        File.Move(marker + ".away", marker, overwrite: true);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Store.Days.ShouldBeEmpty();

        async Task FailsAsync(string reason)
        {
            (await Archiver().TickAsync(Ct)).ShouldBeFalse();
            _passes.Snapshot().Single(p => p.Kind == HistoryJobKind.Archive).Error.ShouldBe(reason);
            Store.Days[day].Count.ShouldBe(1);
            Files().Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task HIS_U_045_Rows_that_a_file_holds_are_not_written_again_and_new_ones_get_the_next_number()
    {
        var known = Guid.NewGuid();
        Store.Days[Old] = [(known, 5, "a"), (Guid.NewGuid(), 5, "b")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        // The same again: no file. Another version, and a row nobody saw: one file with both.
        Store.Waiting[Old] = [(known, 5, "a")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Files().Count.ShouldBe(1);
        Store.Waiting.ShouldBeEmpty();
        Store.Waiting[Old] = [(known, 5, "a"), (known, 6, "a2"), (Guid.NewGuid(), 1, "c")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Store.Notes[Old].Files.Select(f => (f.Number, f.Rows)).ShouldBe([(1, 2), (2, 2)]);

        // The database was restored from a backup and forgot the archive.
        Store.Notes.Clear();
        Store.Target = null;
        Store.Days[Old] = [(known, 6, "a2"), (Guid.NewGuid(), 9, "d")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Store.Notes[Old].Files.Select(f => (f.Number, f.Rows)).ShouldBe([(1, 2), (2, 2), (3, 1)], "the files that were there are noted again");
        await AssertNotedAsync();

        // Cut between the name of a file and its note: no new file, and the one that is there gets its note.
        Store.Notes[Old] = (null, [.. Store.Notes[Old].Files.Take(2)]);
        Store.Days[Old] = [(known, 6, "a2")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Files().Count.ShouldBe(3);
        await AssertNotedAsync();

        // The files were moved away: their numbers are not used again.
        foreach (var file in Files())
        {
            File.Delete(file);
        }

        Store.Waiting[Old] = [(known, 6, "a2")];
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Path.GetFileName(Files().ShouldHaveSingleItem()).ShouldEndWith(".4.parquet");

        async Task AssertNotedAsync()
        {
            Store.Notes[Old].Files.Count.ShouldBe(Files().Count);
            foreach (var file in Store.Notes[Old].Files)
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(_root.FullName, file.Path), Ct);
                file.Bytes.ShouldBe(bytes.Length);
                file.Sha256.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            }
        }
    }

    [Fact]
    public async Task HIS_U_046_A_day_with_personal_data_waits_for_the_purge_and_the_others_do_not()
    {
        Store.Days[Old] = [(Guid.NewGuid(), 1, "a")];
        Store.Days[Old.AddDays(1)] = [(Guid.NewGuid(), 1, "b")];
        Store.Unpurged.Add(Old);

        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        Store.Days.Keys.ShouldBe([Old]);
        _passes.Snapshot().Single(p => p.Kind == HistoryJobKind.Archive).WaitingDays.ShouldBe(1);
        Store.Unpurged.Clear();
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        Store.Days.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_U_048_With_an_archive_the_purge_takes_a_table_when_its_rows_leave_before_the_personal_limit(bool archive)
    {
        var purger = new PrivacyPurger(
            _h.Store, new PersonalFields(_h.Catalog), new PseudonymKeys(new FakeVault()), archive ? _h.Settings : _h.Settings with { ArchivePath = null }, _h.Time, new RecordingAudit(), _passes,
            _loggers.CreateLogger<PrivacyPurger>());

        (await purger.TickAsync(Ct)).ShouldBeTrue();

        var sooner = _h.Store.PrivacyStore.Sooner!;
        if (archive)
        {
            sooner["property_changes"].ShouldBe(DateOnly.FromDateTime(_h.Time.GetUtcNow().UtcDateTime - HistoryRetentionSettings.Default.PropertyChanges));
        }
        else
        {
            sooner.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task HIS_U_069_A_node_without_an_archive_says_so_while_another_has_one_and_forgets_nobody_in_its_first_day()
    {
        var elsewhere = true;
        _h.Store.RetentionResult = (_, _) => new HistoryRetentionResult(new Dictionary<string, int>(StringComparer.Ordinal), elsewhere);
        var settings = _h.Settings with { ArchivePath = null, NodeId = Guid.NewGuid() };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = new RetentionManager(_h.Store, settings, _h.Time, _h.Metrics, _loggers.CreateLogger<RetentionManager>(), null, _passes).RunAsync(stop.Token);

        await PassesAsync(1);
        _h.Store.ArchiveUses[0].ShouldBe(new HistoryArchiveUse(settings.NodeId, false, null));
        _passes.Snapshot().Single(p => p.Kind == HistoryJobKind.Archive).Scheduled.ShouldBeFalse();

        // It looks again by the hour, not by the day.
        for (var pass = 2; pass <= 25; pass++)
        {
            _h.Time.Advance(settings.ArchiveInterval);
            await PassesAsync(pass);
        }

        _h.Store.ArchiveUses[^2].Keep.ShouldBeNull();
        _h.Store.ArchiveUses[^1].Keep.ShouldBe(TimeSpan.FromDays(7));
        elsewhere = false;
        _h.Time.Advance(settings.ArchiveInterval);
        await PassesAsync(26);
        await stop.CancelAsync();
        await loop;
        _passes.Snapshot().ShouldNotContain(p => p.Kind == HistoryJobKind.Archive);

        async Task PassesAsync(int count)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while ((_h.Store.ArchiveUses.Count < count || !_passes.Snapshot().Any(p => p.Kind == HistoryJobKind.Retention)) && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Yield();
            }

            _h.Store.ArchiveUses.Count.ShouldBe(count);
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("false", "/data/archive", null)]
    [InlineData("true", "/data/archive", null)]
    [InlineData("yes", "/data/archive", "History:Archive:Enabled")]
    [InlineData("true", null, "History:Archive:Path")]
    [InlineData("true", "archive", "History:Archive:Path")]
    public void HIS_U_047_The_archive_is_off_by_default_and_needs_a_full_path(string? enabled, string? path, string? problem)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["History:Archive:Enabled"] = enabled, ["History:Archive:Path"] = path }).Build();
        if (problem is null)
        {
            HistoryModule.ReadSettings(configuration).ArchivePath.ShouldBe(enabled == "true" ? path : null);
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => HistoryModule.ReadSettings(configuration)).Message.ShouldContain(problem);
        }
    }

    private static async IAsyncEnumerable<HistoryArchiveRows> Rows(HistoryArchiveRows rows)
    {
        await Task.CompletedTask;
        yield return rows;
    }

    private ArchiveFolder Folder() => new(_root.FullName, new ParquetArchiveFormat());

    private HistoryArchiver Archiver(IArchiveFormat? format = null) =>
        new(_h.Store, _h.Settings, _h.Time, _passes, _loggers.CreateLogger<HistoryArchiver>(), format ?? new ParquetArchiveFormat());

    private List<string> Files() => [.. Directory.EnumerateFiles(_root.FullName, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith(ArchiveFolder.Marker, StringComparison.Ordinal))];

    /// <summary>A disk that gives back something else than was written.</summary>
    private sealed class FaultyFormat(string fault) : IArchiveFormat
    {
        private readonly ParquetArchiveFormat _inner = new();

        public string Extension => _inner.Extension;

        public Task WriteAsync(
            Stream file, HistoryArchiveTable table, IReadOnlyDictionary<string, string> metadata, IAsyncEnumerable<HistoryArchiveRows> rows, CancellationToken ct) =>
            fault == "full disk" ? throw new IOException("No space left on device") : _inner.WriteAsync(file, table, metadata, rows, ct);

        public async IAsyncEnumerable<HistoryArchiveRows> ReadAsync(
            Stream file, IReadOnlyList<HistoryArchiveColumn> columns, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var rows in _inner.ReadAsync(file, columns, ct))
            {
                if (fault == "missing row")
                {
                    yield return rows with { Count = rows.Count - 1 };
                    continue;
                }

                ((string?[])rows.Columns[3])[fault == "value" ? 0 : 1] = fault == "value" ? "b" : "";
                yield return rows;
            }
        }
    }
}
