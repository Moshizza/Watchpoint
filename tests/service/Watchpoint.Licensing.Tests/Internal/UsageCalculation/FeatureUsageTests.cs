using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

/// <summary>What the site uses, from what it has (#1031).</summary>
[Trait("layer", "U")]
[Trait("spec", "LIC")]
public class FeatureUsageTests
{
    private readonly List<Connection> _connections = [];
    private readonly List<PackageInfo> _packages = [];
    private readonly List<IOptionUsage> _options = [];
    private readonly List<HostInfo> _hosts = [];
    private bool _loaded = true;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<FeaturesInUse> LookAsync() => new FeatureUsage(
        () => Stub.Of<IConnectionsLifecycle>(_ => _loaded),
        () => Stub.Of<IConnectionManager>(_ => (IReadOnlyList<Connection>)_connections),
        () => Stub.Of<IPackageCatalog>(args => _packages.Find(p => p.Id == (PackageId)args[0]!) is { } p ? Result.Success(p) : Error.NotFound("irt.package.not_found")),
        () => _options, NullLogger<FeatureUsage>.Instance).LookAsync(Ct);

    private void Connect(string package, string licenceClass, string? key, bool enabled = true, bool installed = true)
    {
        var id = PackageId.FromTrusted("vendor." + package);
        _connections.Add(new Connection(ConnectionId.New(), LocalizedName.Of(package), id, new SemVersion(1, 0, 0), "s", default, new Dictionary<string, SecretId>(), LocationId.New(),
            HostMode.InProcess, null, enabled, false, TimeSpan.FromHours(1), null, 1));
        if (installed)
        {
            _packages.Add(new PackageInfo(id, new SemVersion(1, 0, 0), PackageState.Active, "v", "c", "s", null, [], new LicenceRequirement(licenceClass, key), [], "inProcessAllowed", [], false,
                DateTimeOffset.UnixEpoch));
        }
    }

    [Fact]
    public async Task LIC_U_325_The_features_in_use_are_those_of_the_connections_and_options_that_are_switched_on()
    {
        Connect("salto", "standard", "salto");
        Connect("modbus", "included", null);
        Connect("milestone", "advanced", "milestone", enabled: false);
        _options.Add(new Option("opt.scripting", () => new OptionUse(true, true)));
        _options.Add(new Option("opt.reports.scheduled", () => new OptionUse(false)));

        var look = await LookAsync();

        look.Keys.Order(StringComparer.Ordinal).ShouldBe(["int.salto", "opt.scripting"]);
        (look.Known, look.ScriptsRun).ShouldBe((true, true));
    }

    [Theory]
    [InlineData("the connections are not loaded")]
    [InlineData("a package is not on this node")]
    [InlineData("a module cannot say")]
    [InlineData("a module fails")]
    public async Task LIC_U_325_What_cannot_be_looked_at_is_said_to_be_not_known(string what)
    {
        Connect("salto", "standard", "salto");
        switch (what)
        {
            case "the connections are not loaded":
                _loaded = false;
                break;
            case "a package is not on this node":
                Connect("gone", "standard", "gone", installed: false);
                break;
            case "a module cannot say":
                _options.Add(new Option("opt.scripting", () => null));
                break;
            default:
                _options.Add(new Option("opt.scripting", () => throw new InvalidOperationException("Away.")));
                break;
        }

        var look = await LookAsync();

        look.Known.ShouldBeFalse();
        look.ScriptsRun.ShouldBeNull();
        look.Keys.ShouldBe(_loaded ? ["int.salto"] : []);
    }

    [Fact]
    public void LIC_U_326_The_remote_hosts_are_those_that_are_paired_and_switched_on_and_not_known_before_they_are_loaded()
    {
        _hosts.AddRange([Host(HostKind.Remote, true), Host(HostKind.Remote, false), Host(HostKind.Isolated, true)]);
        var source = new RegisteredRemoteHosts(() => Stub.Of<IHostRegistryStartup>(_ => _loaded), () => Stub.Of<IHostRegistry>(_ => (IReadOnlyList<HostInfo>)_hosts));

        source.CountEnabled().ShouldBe(1);

        _loaded = false;
        source.CountEnabled().ShouldBeNull();
        new RegisteredRemoteHosts(() => null, () => null).CountEnabled().ShouldBeNull();
    }

    private static HostInfo Host(HostKind kind, bool enabled) =>
        new(HostId.New(), kind, LocalizedName.Of("h"), default, null, null, null, null, null, [], null, null, null, enabled);

    private sealed class Option(string key, Func<OptionUse?> look) : IOptionUsage
    {
        public string OptionKey => key;

        public Task<OptionUse?> LookAsync(CancellationToken ct) => Task.FromResult(look());
    }
}

/// <summary>An interface of which a test needs one answer.</summary>
public class Stub : DispatchProxy
{
    private Func<object?[], object?> _answer = null!;

    public static T Of<T>(Func<object?[], object?> answer)
        where T : class
    {
        var proxy = Create<T, Stub>();
        ((Stub)(object)proxy)._answer = answer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(args ?? []);
}
