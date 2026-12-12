using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>
/// A package whose connector does nothing on its own: it hands its context to the test (through process-wide
/// <see cref="AppDomain"/> data, the only channel shared with the connector's load context) and describes whatever
/// inventory the test sets. The test then drives the sink, the device map and the store as a real connector would.
/// </summary>
internal static class ProbePackage
{
    public const string Id = "vendor.probe";
    public const string ServerNativeId = "probe-server";
    private const string ContextKey = "watchpoint.contract.probe.context/";
    private const string InventoryKey = "watchpoint.contract.probe.inventory/";
    private const string InitializedKey = "watchpoint.contract.probe.initialized/";

    /// <summary>Serialises connection creation: until a connection has its own inventory it describes the default one.</summary>
    private static readonly SemaphoreSlim _creating = new(1, 1);

    private const string Source = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Watchpoint.Integration.Abstractions;
        using Watchpoint.Integration.Abstractions.Context;
        using Watchpoint.Integration.Abstractions.Model;
        using Watchpoint.Kernel.Results;

        namespace Vendor.Probe;

        [Connector("vendor.probe.server")]
        public sealed class ProbeConnector : IConnector
        {
            private IConnectorContext _context;

            public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
            {
                _context = context;
                var id = context.Connection.Id.ToString("D");
                AppDomain.CurrentDomain.SetData("watchpoint.contract.probe.context/" + id, context);
                var count = AppDomain.CurrentDomain.GetData("watchpoint.contract.probe.initialized/" + id) as int? ?? 0;
                AppDomain.CurrentDomain.SetData("watchpoint.contract.probe.initialized/" + id, count + 1);
                return new ValueTask<Result>(Result.Success());
            }

            public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => new(ConnectionTestResult.Succeeded());

            public ValueTask StartAsync(CancellationToken ct)
            {
                _context.Health.Report(ConnectionStatus.Connected);
                return default;
            }

            public ValueTask StopAsync(CancellationToken ct) => default;

            public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) =>
                new((InventorySnapshot)(AppDomain.CurrentDomain.GetData("watchpoint.contract.probe.inventory/" + _context.Connection.Id.ToString("D"))
                    ?? AppDomain.CurrentDomain.GetData("watchpoint.contract.probe.inventory/default")));

            public ValueTask DisposeAsync() => default;
        }
        """;

    /// <summary>Builds the package (server type <c>vendor.probe.server</c>, connector class <c>Vendor.Probe.ProbeConnector</c>).</summary>
    public static TestPackage Package(string version = "1.0.0")
    {
        var package = new TestPackage(Id, version);
        return package.WithConnectorAssembly(TestAssemblies.Compile(package.AssemblyName, Source), $"{package.AssemblyName}::Vendor.Probe.ProbeConnector");
    }

    /// <summary>Installs the package, creates an in-process connection (started, auto-import on) and waits for its connector.</summary>
    public static async Task<(ConnectionId Id, IConnectorContext Context)> ConnectAsync(ContractNode node, InventorySnapshot inventory, bool install = true,
        string password = "probe-password")
    {
        if (install)
        {
            await MeterPackage.InstallAsync(node, Package());
        }

        using var settings = JsonDocument.Parse("{}");
        var manager = node.Get<IConnectionManager>();
        var request = new NewConnection(LocalizedName.Of("Probe"), PackageId.FromTrusted(Id), null, Id + ".server", settings.RootElement.Clone(),
            new Dictionary<string, string> { ["password"] = password }, node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true)
        {
            HostMode = HostMode.InProcess,
        };
        Kernel.Results.Result<ConnectionId> created;
        await _creating.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            AppDomain.CurrentDomain.SetData(InventoryKey + "default", inventory);
            created = await manager.CreateAsync(request, Builders.Context, TestContext.Current.CancellationToken);
            created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + created.Error.DeveloperDetail);
            SetInventory(created.Value, inventory);
        }
        finally
        {
            _creating.Release();
        }

        var context = await ContextAsync(created.Value, 1);
        await Eventually.UntilAsync(() => manager.GetStatus(created.Value).State == ConnectionState.Connected, TestTimeouts.Container,
            "the probe connection connected", ct: TestContext.Current.CancellationToken);
        return (created.Value, context);
    }

    /// <summary>Sets what the connector describes.</summary>
    public static void SetInventory(ConnectionId connection, InventorySnapshot inventory) =>
        AppDomain.CurrentDomain.SetData(InventoryKey + connection.Value.ToString("D"), inventory);

    /// <summary>Waits until the connector of <paramref name="connection"/> has been initialised <paramref name="times"/> times; returns its context.</summary>
    public static async Task<IConnectorContext> ContextAsync(ConnectionId connection, int times)
    {
        var id = connection.Value.ToString("D");
        await Eventually.UntilAsync(() => AppDomain.CurrentDomain.GetData(InitializedKey + id) is int count && count >= times, TestTimeouts.Container,
            "the probe connector initialised", ct: TestContext.Current.CancellationToken);
        return (IConnectorContext)AppDomain.CurrentDomain.GetData(ContextKey + id)!;
    }

    /// <summary>An inventory of the probe server and <paramref name="doors"/> doors <c>door-0</c>…</summary>
    public static InventorySnapshot Inventory(int doors) => new(
        [new InventoryServerItem(ServerNativeId, null, Id + ".server", "1.0.0", "Probe", new Dictionary<string, Kernel.Values.WpValue>())],
        [.. Enumerable.Range(0, doors).Select(i => new InventoryDeviceItem("door-" + i, ServerNativeId, null, "ac.door", "1.0.0", "Door " + i,
            new Dictionary<string, Kernel.Values.WpValue>(), [], []))],
        IsComplete: true);

    /// <summary>The key of door <paramref name="index"/>.</summary>
    public static DeviceKey Door(int index) => new(ServerNativeId, "door-" + index);
}
