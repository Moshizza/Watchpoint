using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>A licence that names the key in the chip of a server (spec LIC §5.4, ADR-005), and what an honest site sees when the chip changes.</summary>
public class ChipKeyTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly string _key = FakeChip.NewKey("first");
    private static readonly string _other = FakeChip.NewKey("second");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_U_224_The_key_decides_and_the_parts_are_only_shown()
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;

        // A new disk, network card, processor and system in the same server, and a start after it.
        await node.MoveAsync(FakeFootprintCollector.NonMatchingFootprint);
        node.Restart();

        var status = await node.EvaluateAsync();
        status.Issues.ShouldBeEmpty();
        status.State.ShouldBe(LicenceState.Licensed);
        status.Licence!.NodeMatches.ShouldBe([new NodeFootprintMatch(node.Id, 0, ChipKey: true)]);
    }

    /// <summary>What can happen to the chip of a server that stays the same.</summary>
    public static TheoryData<string, string> Changes => new()
    {
        { "cleared", LicenceValidator.ChipReason },
        { "switched off", LicenceValidator.ChipReason },
        { "silent", LicenceValidator.ChipUnusableReason },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task LIC_U_225_A_site_whose_chip_changed_works_for_14_days_and_goes_on_with_a_new_licence(string change, string reason)
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;
        Change(node.Chip, change);

        var status = await node.EvaluateAsync();

        var issue = status.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil - issue.Since, issue.Details["reason"]).ShouldBe((FootprintMismatch, 14 * _day, reason));
        status.Licence!.NodeMatches.ShouldBe([new NodeFootprintMatch(node.Id, 5, ChipKey: false)]);
        await site.PassAsync((14 * _day) - TimeSpan.FromHours(1));
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace);

        // The request for a new licence has what the node has now.
        await node.MoveAsync(FakeFootprintCollector.MatchingFootprint);
        await node.RenewAsync();
        status = await node.EvaluateAsync();
        status.Issues.ShouldBeEmpty();
        status.State.ShouldBe(LicenceState.Licensed);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task LIC_U_225_The_finding_ends_by_itself_when_the_licensed_key_is_back(string change, string reason)
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;
        Change(node.Chip, change);
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Details["reason"].ShouldBe(reason);

        (node.Chip.Key, node.Chip.Fault) = (_key, null);

        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_226_A_licence_without_a_key_goes_by_the_parts_whatever_the_chip_does()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;

        foreach (var key in new[] { _key, _other, null })
        {
            node.Chip.Key = key;
            (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        }

        node.Chip.Key = _key;
        await node.MoveAsync(FakeFootprintCollector.NonMatchingFootprint);
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_227_Another_server_is_not_told_that_its_chip_changed()
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;
        node.Chip.Key = _other;
        await node.MoveAsync(FakeFootprintCollector.NonMatchingFootprint);

        var issue = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();

        issue.Kind.ShouldBe(FootprintMismatch);
        issue.Details.ShouldNotContainKey("reason");
    }

    [Fact]
    public async Task LIC_U_228_A_licence_for_the_key_of_another_server_is_not_accepted()
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;
        var licence = site.NextLicence();
        node.Chip.Key = _other;

        var refused = await node.ImportAsync(licence);

        refused.Error.Code.Value.ShouldBe(LicensingErrors.ChipKeyMismatch);
        node.Chip.Key = _key;
        (await node.ImportAsync(licence)).ShouldBeSuccess();

        // A server with other parts as well is told so, and not of its chip.
        node.Chip.Key = _other;
        await node.MoveAsync(FakeFootprintCollector.NonMatchingFootprint);
        (await node.ImportAsync(licence)).Error.Code.Value.ShouldBe(LicensingErrors.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_229_In_a_cluster_only_the_node_whose_chip_changed_has_the_finding()
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key, _other);
        using var _ = site;
        var second = site.Nodes[1];
        (await second.EvaluateAsync()).Issues.ShouldBeEmpty();

        second.Chip.Key = FakeChip.NewKey("third");
        await second.MoveAsync(FakeFootprintCollector.MatchingFootprint);

        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        var issue = (await second.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil - issue.Since, issue.Details["reason"]).ShouldBe((NodeNotLicensed, 14 * _day, LicenceValidator.ChipReason));

        // The new licence names what both have now.
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        (await second.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_229_When_the_chips_of_all_nodes_changed_none_of_them_is_the_licensed_one()
    {
        var (site, _) = await LicensedSite.CreateWithKeysAsync(_key, _other);
        using var _ = site;
        foreach (var node in site.Nodes)
        {
            node.Chip.Key = FakeChip.NewKey("new " + node.Id);
            await node.MoveAsync(FakeFootprintCollector.MatchingFootprint);
        }

        foreach (var node in site.Nodes)
        {
            (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(FootprintMismatch);
        }
    }

    [Fact]
    public async Task LIC_U_230_The_chip_of_a_virtual_machine_or_a_container_is_not_asked()
    {
        foreach (var kind in Enum.GetValues<VirtualisationKind>().Except([VirtualisationKind.None]))
        {
            var chip = new FakeChip { Key = _key };
            var keys = new ChipKeys(chip, new FakeFootprintCollector { Kind = kind }, new FakeTimeProvider(), new Lines());

            (await keys.ReadAsync(Ct)).ShouldBe(new ChipReading(ChipState.Virtual), kind.ToString());

            chip.Asked.ShouldBe(0);
        }
    }

    [Fact]
    public async Task LIC_U_231_A_chip_that_hangs_is_waited_for_once_and_holds_up_nothing_after_that()
    {
        var time = new FakeTimeProvider();
        using var answers = new ManualResetEventSlim();
        var chip = new FakeChip { Key = _key, Wait = answers };
        var keys = new ChipKeys(chip, new FakeFootprintCollector(), time, new Lines());

        var first = keys.ReadAsync(Ct);
        time.Advance(ChipKeys.Patience);
        (await first).ShouldBe(new ChipReading(ChipState.Unusable));

        foreach (var _ in Enumerable.Range(0, 3))
        {
            var again = keys.ReadAsync(Ct);
            again.IsCompleted.ShouldBeTrue("nothing waits for it again");
            (await again).ShouldBe(new ChipReading(ChipState.Unusable));
        }

        // On a busy machine the chip is asked a moment later than the time passes, so its end is awaited.
        answers.Set();
        (await keys.Running!.WaitAsync(Ct)).Key.ShouldBe(_key);
        chip.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_231_A_chip_that_always_needs_longer_has_its_key_from_the_second_time_on()
    {
        var time = new FakeTimeProvider();
        var chip = new FakeChip { Key = _key };
        var keys = new ChipKeys(chip, new FakeFootprintCollector(), time, new Lines());

        for (var i = 0; i < 4; i++)
        {
            using var answers = new ManualResetEventSlim();
            chip.Wait = answers;
            var reading = keys.ReadAsync(Ct);
            time.Advance(ChipKeys.Patience);
            (await reading).State.ShouldBe(i == 0 ? ChipState.Unusable : ChipState.Present, $"time {i + 1}");
            answers.Set();
            await keys.Running!.WaitAsync(Ct);
        }
    }

    [Fact]
    public async Task LIC_U_231_A_chip_that_hangs_holds_up_the_start_of_a_node_only_once()
    {
        var (site, node) = await LicensedSite.CreateWithKeysAsync(_key);
        using var _ = site;
        using var answers = new ManualResetEventSlim();
        node.Chip.Wait = answers;
        node.Restart();

        // The footprint and the evaluation both ask the chip.
        var start = node.StartAsync();
        site.Time.Advance(ChipKeys.Patience);
        await start.WaitAsync(TimeSpan.FromSeconds(30), Ct); // The time of the node stands still: a second wait would never end.

        ChipKeys.Patience.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(5));
        var issue = node.Validator.Cached!.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.Details["reason"]).ShouldBe((FootprintMismatch, LicenceValidator.ChipUnusableReason));
        answers.Set();
    }

    [Fact]
    public async Task LIC_U_231_A_chip_that_cannot_be_used_is_written_to_the_log_once_each_time_it_begins()
    {
        var chip = new FakeChip { Fault = new UnauthorizedAccessException() };
        var log = new Lines();
        var keys = new ChipKeys(chip, new FakeFootprintCollector(), new FakeTimeProvider(), log);

        (await keys.ReadAsync(Ct)).State.ShouldBe(ChipState.Unusable);
        (await keys.ReadAsync(Ct)).State.ShouldBe(ChipState.Unusable);
        log.Count.ShouldBe(1);
        chip.Fault = null;
        (await keys.ReadAsync(Ct)).State.ShouldBe(ChipState.Missing);
        chip.Fault = new IOException();
        (await keys.ReadAsync(Ct)).State.ShouldBe(ChipState.Unusable);
        log.Count.ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_236_The_last_evaluation_of_a_version_without_the_key_is_read()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var stored = JsonSerializer.SerializeToNode(node.Records.ReadStatus()!, LicensingJsonContext.Default.StoredStatus)!.ToJsonString();
        stored.ShouldContain("chipKey");

        var read = JsonSerializer.Deserialize(stored.Replace(",\"chipKey\":null", "", StringComparison.Ordinal), LicensingJsonContext.Default.StoredStatus)!;

        read.Licence!.NodeMatches.ShouldBe([new NodeFootprintMatch("node-1", 5, ChipKey: null)]);
    }

    [Fact]
    public void LIC_U_237_A_chip_that_signs_with_another_key_than_it_shows_is_not_believed()
    {
        using var shown = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var used = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        ChipProof.Of(shown, shown.SignHash).Key.ShouldBe(NodeFootprint.ChipKeyOf(shown.ExportSubjectPublicKeyInfo()));
        Should.Throw<CryptographicException>(() => ChipProof.Of(shown, used.SignHash));
    }

    private static void Change(FakeChip chip, string change) => (chip.Key, chip.Fault) = change switch
    {
        "cleared" => (_other, null),
        "switched off" => (null, null),
        _ => (_key, new IOException("No answer.")),
    };

    private sealed class Lines : ILogger<ChipKeys>
    {
        public int Count { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Count++;
    }
}

/// <summary>A chip with a key, without one, or with a fault.</summary>
internal sealed class FakeChip : IChip
{
    public string? Key { get; set; }

    public Exception? Fault { get; set; }

    public ManualResetEventSlim? Wait { get; set; }

    public int Asked { get; private set; }

    public static string NewKey(string name) => NodeFootprint.ChipKeyOf(Encoding.UTF8.GetBytes(name));

    public ChipReading Read()
    {
        Asked++;
        Wait?.Wait(TestContext.Current.CancellationToken);
        return Fault is { } fault ? throw fault : Key is { } key ? new ChipReading(ChipState.Present, key) : ChipReading.Missing;
    }
}
