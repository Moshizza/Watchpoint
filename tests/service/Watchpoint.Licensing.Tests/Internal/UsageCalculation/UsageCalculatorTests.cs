using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

public class UsageCalculatorTests
{
    private static readonly TypeRef FullType = new(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));
    private static readonly TypeRef LightType = new(TypeId.FromTrusted("ac.reader"), new SemVersion(1, 0, 0));
    private static readonly TypeRef FreeType = new(TypeId.FromTrusted("sys.server"), new SemVersion(1, 0, 0));

    private static (UsageCalculator Calculator, FakeRegistryReader Registry, FakeSessionRegistry Sessions, FakeMobileUserSightings Mobile,
        FakeRemoteHostsSource RemoteHosts, FakeFeatureUsageSource Features, Microsoft.Extensions.Time.Testing.FakeTimeProvider Time) Build(
        params string[] features)
    {
        var registry = new FakeRegistryReader();
        var classes = new FakeLicenceClassResolver();
        classes.Classes[FullType] = LicenceClass.Full;
        classes.Classes[LightType] = LicenceClass.Light;
        classes.Classes[FreeType] = LicenceClass.Free;
        var sessions = new FakeSessionRegistry();
        var mobile = new FakeMobileUserSightings();
        var remoteHosts = new FakeRemoteHostsSource(3);
        var featureUsage = new FakeFeatureUsageSource(features);
        var time = TestTime.CreateProvider();
        var calculator = new UsageCalculator(registry, classes, sessions, mobile, remoteHosts, featureUsage, time);
        return (calculator, registry, sessions, mobile, remoteHosts, featureUsage, time);
    }

    [Fact]
    public async Task LIC_U_021_Device_units_weighted_by_licence_class_full_light_free()
    {
        var (calculator, registry, _, _, _, _, _) = Build();
        registry.Devices.Add(FakeRegistryReader.MakeDevice(type: FullType));
        registry.Devices.Add(FakeRegistryReader.MakeDevice(type: LightType));
        registry.Devices.Add(FakeRegistryReader.MakeDevice(type: FreeType));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).DeviceUnits.ShouldBe(1.1m);
    }

    [Fact]
    public async Task LIC_U_146_Units_by_class_and_by_category_add_up_to_the_total()
    {
        var registry = new FakeRegistryReader();
        var classes = new FakeLicenceClassResolver { Classes = { [FullType] = LicenceClass.Full, [LightType] = LicenceClass.Light, [FreeType] = LicenceClass.Free } };
        classes.Categories[FullType] = Category.AccessControl;
        classes.Categories[LightType] = Category.AccessControl;
        foreach (var type in new[] { FullType, LightType, LightType, FreeType })
        {
            registry.Devices.Add(FakeRegistryReader.MakeDevice(type: type));
        }

        registry.Devices.Add(FakeRegistryReader.MakeDevice(enabled: false, type: FullType));
        using var calculator = new UsageCalculator(registry, classes, new FakeSessionRegistry(), new FakeMobileUserSightings(), new FakeRemoteHostsSource(),
            new FakeFeatureUsageSource(), TestTime.CreateProvider());

        var usage = await calculator.ComputeAsync(TestContext.Current.CancellationToken);

        usage.DeviceUnits.ShouldBe(1.2m);
        usage.UnitsByClass.ShouldBe([new("full", 1, 1m), new("light", 2, 0.2m), new("free", 1, 0m)]);
        usage.UnitsByCategory.ShouldBe([new("accessControl", 3, 1.2m), new("unknown", 1, 0m)]);
    }

    [Fact]
    public async Task LIC_U_022_Disabled_devices_do_not_count()
    {
        var (calculator, registry, _, _, _, _, _) = Build();
        registry.Devices.Add(FakeRegistryReader.MakeDevice(enabled: true, type: FullType));
        registry.Devices.Add(FakeRegistryReader.MakeDevice(enabled: false, type: FullType));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).DeviceUnits.ShouldBe(1m);
    }

    [Fact]
    public async Task LIC_U_022_Orphaned_devices_do_not_count()
    {
        var (calculator, registry, _, _, _, _, _) = Build();
        registry.Devices.Add(FakeRegistryReader.MakeDevice(orphaned: false, type: FullType));
        registry.Devices.Add(FakeRegistryReader.MakeDevice(orphaned: true, type: FullType));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).DeviceUnits.ShouldBe(1m);
    }

    [Fact]
    public async Task LIC_U_023_Light_devices_sum_to_the_correct_decimal()
    {
        var (calculator, registry, _, _, _, _, _) = Build();
        for (var i = 0; i < 3; i++)
        {
            registry.Devices.Add(FakeRegistryReader.MakeDevice(type: LightType));
        }

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).DeviceUnits.ShouldBe(0.3m);
    }

    [Fact]
    public async Task LIC_U_024_Desktop_seats_count_distinct_client_instances_once_even_with_several_windows()
    {
        var (calculator, _, sessions, _, _, _, _) = Build();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "instance-1"));
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "instance-1")); // second window, same instance
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "instance-2"));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).DesktopSeats.ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_024_Web_seats_counted_separately_from_desktop()
    {
        var (calculator, _, sessions, _, _, _, _) = Build();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "d1"));
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Web, "w1"));
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Web, "w2"));

        var usage = await calculator.ComputeAsync(TestContext.Current.CancellationToken);
        usage.DesktopSeats.ShouldBe(1);
        usage.WebSeats.ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_025_Mobile_users_counted_within_the_30_day_window()
    {
        var (calculator, _, sessions, mobile, _, _, time) = Build();
        var oldUser = UserId.New();
        mobile.LastSeen[oldUser.Value] = time.GetUtcNow() - TimeSpan.FromDays(40);
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "m1"));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).MobileUsers.ShouldBe(1); // only the freshly-seen mobile session; the 40-day-old sighting dropped out
    }

    [Fact]
    public async Task LIC_U_025_Mobile_session_now_counts_towards_the_window_immediately()
    {
        var (calculator, _, sessions, _, _, _, _) = Build();
        var user = UserId.New();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "m1", user));

        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).MobileUsers.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_026_Nodes_is_one_before_cluster_M9()
    {
        var (calculator, _, _, _, _, _, _) = Build();
        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).Nodes.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_027_Remote_hosts_reports_the_source_count()
    {
        var (calculator, _, _, _, _, _, _) = Build();
        (await calculator.ComputeAsync(TestContext.Current.CancellationToken)).RemoteHosts.ShouldBe(3);
    }

    [Fact]
    public async Task LIC_U_028_Features_and_options_in_use_are_reported()
    {
        var (calculator, _, _, _, _, _, _) = Build("int.salto", "opt.scripting");
        var usage = await calculator.ComputeAsync(TestContext.Current.CancellationToken);
        usage.Features.ShouldContain("int.salto");
        usage.Features.ShouldContain("opt.scripting");
    }

    [Fact]
    public void LIC_U_030_ScheduleRecompute_debounces_bursts_of_changes()
    {
        var (calculator, registry, _, _, _, _, time) = Build();
        var raised = new List<Watchpoint.Licensing.Contracts.Usage>();
        calculator.Recomputed += raised.Add;

        registry.RaiseChanged();
        time.Advance(TimeSpan.FromSeconds(2));
        registry.RaiseChanged(); // restarts the debounce window
        time.Advance(TimeSpan.FromSeconds(2));
        raised.ShouldBeEmpty(); // still within 5s of the latest change

        time.Advance(TimeSpan.FromSeconds(3));
        raised.Count.ShouldBe(1); // fires once, 5s after the last change
    }

    [Fact]
    public void LIC_U_081_A_failed_recompute_is_logged_and_the_next_change_computes_again()
    {
        var registry = new FakeRegistryReader();
        var sessions = new FakeSessionRegistry();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Mobile, "m1"));
        var mobile = new FakeMobileUserSightings { Failure = new InvalidOperationException("database unreachable") };
        var time = TestTime.CreateProvider();
        var logger = new EventIdLogger();
        using var calculator = new UsageCalculator(registry, new FakeLicenceClassResolver(), sessions, mobile, new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), time,
            logger);
        var raised = new List<Watchpoint.Licensing.Contracts.Usage>();
        calculator.Recomputed += raised.Add;

        registry.RaiseChanged();
        time.Advance(UsageCalculator.RecomputeDebounce);
        raised.ShouldBeEmpty();
        logger.EventIds.ShouldBe([3422]);

        mobile.Failure = null;
        registry.RaiseChanged();
        time.Advance(UsageCalculator.RecomputeDebounce);
        raised.ShouldHaveSingleItem().MobileUsers.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_082_One_computation_runs_at_a_time()
    {
        var (calculator, _, _, mobile, _, _, _) = Build();
        mobile.Hold = new TaskCompletionSource();
        var first = calculator.ComputeAsync(TestContext.Current.CancellationToken);
        var second = calculator.ComputeAsync(TestContext.Current.CancellationToken);
        mobile.Counting.ShouldBe(1);
        second.IsCompleted.ShouldBeFalse();

        mobile.Hold.SetResult();
        await Task.WhenAll(first, second);
        mobile.Counting.ShouldBe(2);
    }
}
