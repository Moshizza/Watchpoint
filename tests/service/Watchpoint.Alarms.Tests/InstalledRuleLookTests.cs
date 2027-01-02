using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>A rule that the program installs looks once at the devices that are there (spec ALM §4.4).</summary>
[Trait("spec", "ALM")]
public sealed class InstalledRuleLookTests
{
    private readonly Harness _h = new();

    private static AlarmRule Installed(RuleTrigger? trigger = null, TimeSpan? start = null) =>
        Harness.Rule(trigger ?? new RuleTrigger.OnHealth([Connectivity.Offline], []), start: start) with { TemplateKey = "std.test", Version = 1 };

    private void Offline(DeviceId device, int since) =>
        _h.Devices.Conditions[device] = new DeviceCondition(Connectivity.Offline, [], Ids.T0.AddSeconds(since), Ids.T0.AddSeconds(since + 5));

    /// <summary>A tick of every partition, as the pipeline gives them.</summary>
    private List<AlarmRequest> Tick(int seconds, bool replay = false) =>
        [.. Enumerable.Range(0, Partitioning.PartitionCount).SelectMany(p => _partitions[p].Process(new AlarmInput.TickInput(Ids.T0.AddSeconds(seconds), replay, p)))];

    private RuleEvaluator[] _partitions = [];

    private void Start(int budget = 5000) => _partitions = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => _h.NewEvaluator(budget))];

    [Fact]
    public void ALM_U_340_A_device_that_was_down_before_its_rule_raises_once_with_the_time_since_it_is()
    {
        Offline(Ids.D1, -60);
        _h.Devices.Conditions[Ids.D2] = new DeviceCondition(Connectivity.Online, [], Ids.T0, Ids.T0);
        var rule = Installed();
        _h.Load(rule);
        Start();

        Tick(0, replay: true).ShouldBeEmpty("not during a recovery");
        var raise = Tick(1).ShouldHaveSingleItem().ShouldBeOfType<AlarmRequest.Raise>();
        (raise.Source, raise.At, raise.Cause).ShouldBe((Ids.D1, Ids.T0.AddSeconds(-60), "health"));
        Tick(2).ShouldBeEmpty();

        // What is down later comes with its record, not with a second look.
        Offline(Ids.D3, 3);
        Tick(4).ShouldBeEmpty();
        var online = _partitions[Partitioning.Of(Ids.D1)].Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Online, [], Ids.T0.AddSeconds(5)));
        online.ShouldHaveSingleItem().ShouldBeOfType<AlarmRequest.Resolve>();
    }

    [Fact]
    public void ALM_U_341_A_start_delay_counts_from_when_the_device_went_down()
    {
        Offline(Ids.D1, -60);
        Offline(Ids.D2, -200);
        _h.Load(Installed(start: TimeSpan.FromMinutes(2)));
        Start();

        Tick(0).Select(r => (r.Source, r.At)).ShouldBe([(Ids.D2, Ids.T0.AddSeconds(-80))], "its two minutes are over");
        Tick(59).ShouldBeEmpty();
        Tick(60).Select(r => r.Source).ShouldBe([Ids.D1]);
    }

    [Fact]
    public void ALM_U_342_A_state_rule_looks_too()
    {
        _h.Devices.Position(Ids.D1, "heldOpen");
        _h.Devices.Conditions[Ids.D1] = new DeviceCondition(Connectivity.Online, [], Ids.T0.AddHours(-1), Ids.T0.AddSeconds(-30));
        _h.Load(Installed(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\"")));
        Start();

        var raise = Tick(0).ShouldHaveSingleItem().ShouldBeOfType<AlarmRequest.Raise>();
        (raise.Source, raise.At, raise.Cause).ShouldBe((Ids.D1, Ids.T0.AddSeconds(-30), "state"));
    }

    [Fact]
    public void ALM_U_343_What_a_record_would_not_raise_the_look_does_not_either()
    {
        foreach (var device in new[] { Ids.D1, Ids.D2, Ids.D3 })
        {
            Offline(device, -60);
        }

        _h.Facts.Devices[Ids.D1] = _h.Facts.Devices[Ids.D1] with { Maintenance = true };
        _h.Facts.Devices[Ids.D2] = _h.Facts.Devices[Ids.D2] with { Enabled = false };
        _h.Devices.ServerDown.Add(Ids.D3);
        _h.Load(Installed());
        Start();

        Tick(0).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("switched off by its template")]
    [InlineData("made by a person")]
    [InlineData("changed by a person")]
    public void ALM_U_344_Only_an_installed_rule_that_is_on_looks(string which)
    {
        Offline(Ids.D1, -60);
        var rule = Installed();
        _h.Load(which switch
        {
            "switched off by its template" => rule with { Enabled = false },
            "made by a person" => rule with { TemplateKey = null },
            _ => rule with { Version = 2 },
        });
        Start();

        Tick(0).ShouldBeEmpty();
        Tick(1).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_345_Many_devices_take_several_ticks_and_a_node_that_stops_between_them_looks_again()
    {
        var devices = Enumerable.Range(0, 2000).Select(_ => DeviceId.New()).ToArray();
        foreach (var device in devices)
        {
            _h.Facts.Add(device, Ids.Room);
            Offline(device, -60);
        }

        _h.Load(Installed());
        Start(budget: 10);
        var first = Tick(0);
        first.Count.ShouldBeInRange(1, 5 * Partitioning.PartitionCount);

        // The next node begins with the stored state.
        var stored = _partitions.Select(p => p.Export()).ToList();
        Start(budget: 10);
        for (var p = 0; p < stored.Count; p++)
        {
            _partitions[p].Import(stored[p]);
        }

        var all = first;
        for (var second = 1; second < 60; second++)
        {
            all.AddRange(Tick(second));
        }

        all.OfType<AlarmRequest.Raise>().Select(r => r.Source!.Value).Order().ShouldBe(devices.Order());

        // It is done, and a node that starts then knows it.
        _partitions.ShouldAllBe(p => p.Export().Looked!.Count == 1);
    }
}
