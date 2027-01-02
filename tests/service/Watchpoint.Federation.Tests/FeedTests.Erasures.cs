using Shouldly;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Federation.Tests;

/// <summary>What a child deletes is deleted at its central too (spec FED §7).</summary>
public sealed partial class FeedTests
{
    private static readonly FederationFilter _withPeople = _all with { PersonalData = true };

    [Fact]
    public async Task FED_U_102_An_erase_reaches_the_central_in_every_session_until_long_after_it_was_confirmed()
    {
        _samples.Data.Rights.Everything("operate.personalData.view");
        (await _child.Erasures.KeepAsync("h-before", Ct)).ShouldBe(1);
        _clock.Advance(TimeSpan.FromDays(1));
        (await _child.Erasures.KeepAsync("h-1", Ct)).ShouldBe(1);

        // Nobody has chosen what is sent: an erase is for what was sent once.
        await using (var silent = Connect())
        {
            silent.Stores = false;
            await SoonAsync(() => silent.Of("erasures").Select(Person).ShouldBe(["h-before", "h-1"]));
            silent.Of("erasures").ShouldAllBe(i => i.Kind == ItemKinds.Erase);
            (await OpenAsync()).ShouldBe(2);
        }

        await using (var central = Connect())
        {
            await SoonAsync(() => central.Of("erasures").Count.ShouldBe(2));
            await SoonAsync(() => _child.Audit.Records.Count(r => r.Action.ToString() == "federation.erasuresConfirmed").ShouldBe(1));
            (await OpenAsync()).ShouldBe(0);
        }

        // A central that was restored from a backup has them again, and gets the same erases.
        await using var restored = Connect();
        await SoonAsync(() => restored.Of("erasures").Select(Person).ShouldBe(["h-before", "h-1"]));
    }

    [Fact]
    public async Task FED_U_103_After_an_erase_nothing_personal_of_before_leaves_and_nothing_of_it_comes_behind_the_erase()
    {
        _samples.Data.Rights.Everything("operate.personalData.view");
        await ChooseAsync(_withPeople);
        _samples.Now = _clock.GetUtcNow();
        await using var central = Connect();
        _log.Add(Of("h-1", "a.sent"));
        await SoonAsync(() => Texts(central, "a.sent").ShouldBe(["h-1"]));
        var open = _samples.Open();
        _log.Add(_samples.Raised(500, open.Id.Value));
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.Alarm).ShouldBe(1));

        // Another node erases: this one finds it in the database.
        _samples.Now = _clock.GetUtcNow();
        var late = Of("h-1", "a.late");
        var node = _child.Node();
        await node.Links.ReloadAsync(Ct);
        await node.Erasures.KeepAsync("h-1", Ct);
        await SoonAsync(() => central.Of("erasures").Select(Person).ShouldBe(["h-1"]));
        var told = central.Batches.ToList().FindIndex(b => b.Upto.Log == "erasures");
        _log.Add(late);
        _samples.Now = _clock.GetUtcNow() + TimeSpan.FromSeconds(1);
        _log.Add(Of("h-2", "a.after"));
        await SoonAsync(() => Texts(central, "a.after").ShouldBe(["h-2"]));
        Texts(central, "a.late").ShouldBe([null]);
        central.Batches.Skip(told + 1).SelectMany(b => b.Items).ShouldAllBe(i => !i.Document.ToStringUtf8().Contains("h-1", StringComparison.Ordinal));

        // The name in the title of an alarm that is open could be the one of the person.
        await SoonAsync(() => central.Of("log").Last(i => i.Kind == ItemKinds.Alarm).Read<AlarmDocument>().Personal.ShouldBeFalse());
    }

    [Fact]
    public async Task FED_U_104_Who_was_erased_is_forgotten_when_no_central_has_to_be_told_any_more()
    {
        await using var alone = new TestSite("alone", _clock);
        (await alone.Erasures.KeepAsync("h-1", Ct)).ShouldBe(0);
        await using (var db = alone.Database())
        {
            db.Erasures.Single().Person.ShouldBeNull("no other site, so nobody needs to know who it was");
        }

        await _child.Erasures.KeepAsync("h-1", Ct);
        await _child.Erasures.KeepAsync("h-2", Ct);
        var (first, second) = (_child.Erasures.For(_child.Links.All[0])[0], _child.Erasures.For(_child.Links.All[0])[1]);
        (await _child.Erasures.ConfirmedAsync(_link, [first.Id], Ct)).ShouldBe(1);
        await _child.Erasures.SweepAsync(Ct);
        _child.Erasures.For(_child.Links.All[0]).Count.ShouldBe(2, "a backup of the central can still have both");
        _clock.Advance(ErasureStore.Kept);
        await _child.Erasures.SweepAsync(Ct);
        _child.Erasures.For(_child.Links.All[0]).ShouldBe([second], "the central has never confirmed it");

        (await _child.Service.RevokeAsync(_link, _child.Admin, Ct)).ShouldBeSuccess();
        await using var after = _child.Database();
        after.Erasures.ShouldBeEmpty();
    }

    [Fact]
    public async Task FED_U_105_A_child_that_sends_no_personal_data_any_more_can_have_the_rest_deleted()
    {
        await ChooseAsync(_withPeople);
        (await _child.Service.WithdrawAsync(_link, _child.Admin, Result.Success, Ct)).ShouldFailWith("fed.withdraw.still_sent");
        await ChooseAsync(_all);
        (await _child.Service.WithdrawAsync(_link, _child.Admin, () => Error.Forbidden("identity.stepup.required"), Ct)).ShouldFailWith("identity.stepup.required");
        (await _central.Service.WithdrawAsync(_link, _central.Admin, Result.Success, Ct)).ShouldFailWith("fed.filter.child_only");
        (await _child.Service.WithdrawAsync(_link, _child.Admin, Result.Success, Ct)).ShouldBeSuccess();
        _child.Audit.Records.Count(r => r.Action.ToString() == "federation.personalDataWithdrawn").ShouldBe(1);

        await using var central = Connect();
        await SoonAsync(() => central.Of("erasures").Count.ShouldBe(1));
        central.Of("erasures")[0].Read<ErasureDocument>().ShouldBe(new ErasureDocument("personalData", null, _child.Erasures.For(_child.Links.All[0]).Single().Before));
    }

    [Fact]
    public async Task FED_U_106_The_central_keeps_personal_data_no_longer_than_the_child_and_gets_none_that_is_past_that()
    {
        _samples.Data.Rights.Everything("operate.personalData.view");
        await ChooseAsync(_withPeople);
        _limit.Limit = TimeSpan.FromDays(30);
        _samples.Now = _clock.GetUtcNow() - TimeSpan.FromDays(31);
        _log.Add(Of("h-1", "a.past"));
        _samples.Now = _clock.GetUtcNow() - TimeSpan.FromDays(29);
        _log.Add(Of("h-2", "a.young"));
        await using var central = Connect();
        await SoonAsync(() => Texts(central, "a.young").ShouldBe(["h-2"]));
        Texts(central, "a.past").ShouldBe([null]);
        await SoonAsync(() => central.Of("now").Where(i => i.Kind == ItemKinds.PersonalLimit).Select(i => i.Read<PersonalLimitDocument>().Days).ShouldBe([30]));
        _limit.Limit = TimeSpan.FromDays(10);
        await SoonAsync(() => central.Of("now").Where(i => i.Kind == ItemKinds.PersonalLimit).Select(i => i.Read<PersonalLimitDocument>().Days).ShouldBe([30, 10]));
    }

    private static string? Person(Item item) => item.Read<ErasureDocument>().Person;

    private static IEnumerable<string?> Texts(Connected central, string kind) => central.Of("log").Where(i => i.Kind == ItemKinds.Event).Select(i => i.Read<EventDocument>()).Where(e => e.Kind == kind)
        .Select(e => e.Payload.TryGetValue("holderRef", out var value) && value.TryAsString(out var text) ? text : null);

    private LogRecord Of(string person, string kind) => _samples.Event(kind, person, "holderRef");

    private async Task<int> OpenAsync()
    {
        await using var db = _child.Database();
        return db.OpenErasures.Count();
    }

    private sealed class KeptLimit : IPersonalDataLimit
    {
        TimeSpan? IPersonalDataLimit.Limit => Limit;

        public TimeSpan? Limit { get; set; }
    }
}
