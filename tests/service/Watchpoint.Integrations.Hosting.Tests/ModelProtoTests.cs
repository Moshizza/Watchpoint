using Google.Protobuf;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Xunit;
using Proto = Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class ModelProtoTests
{
    private static readonly Watchpoint.Integration.Abstractions.Model.DeviceKey _key = new("srv-1", "door-7");

    [Fact]
    public void IHO_U_005_Connector_model_round_trips_through_the_host_protocol()
    {
        var handle = new Watchpoint.Integration.Abstractions.Model.DeviceHandle(_key, "door", "1.2.0", new Dictionary<string, WpValue> { ["floor"] = WpValue.Int(2) }, ["lock"]);
        var back = Proto.DeviceHandle.Parser.ParseFrom(handle.ToProto().ToByteArray()).ToModel();
        back.Key.ShouldBe(_key);
        back.TypeId.ShouldBe("door");
        back.Attributes["floor"].ShouldBe(WpValue.Int(2));
        back.UnsupportedOptionalCapabilities.ShouldBe(["lock"]);

        var inventory = new InventorySnapshot(
            [new InventoryServerItem("srv-1", null, "server", "1.0.0", "Acme", new Dictionary<string, WpValue>())],
            [new InventoryDeviceItem("door-7", "srv-1", "panel-1", "door", "1.2.0", "Door 7", new Dictionary<string, WpValue> { ["x"] = WpValue.String("y") }, [], [new InventoryLinkItem("camera", "cam-1", null)])],
            true);
        var inv = Inventory.Parser.ParseFrom(inventory.ToProto().ToByteArray()).ToModel();
        inv.IsComplete.ShouldBeTrue();
        inv.Servers.Single().ParentNativeId.ShouldBeNull();
        inv.Devices.Single().ParentNativeId.ShouldBe("panel-1");
        inv.Devices.Single().Links.Single().ShouldBe(new InventoryLinkItem("camera", "cam-1", null));
        inv.Devices.Single().VendorAttributes["x"].ShouldBe(WpValue.String("y"));

        var command = new ConnectorCommand(Guid.CreateVersion7(), handle, "unlock", new Dictionary<string, WpValue> { ["seconds"] = WpValue.Int(5) },
            new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), 2, Watchpoint.Integration.Abstractions.Model.CommandPriority.High);
        var cmd = Command.Parser.ParseFrom(command.ToProto().ToByteArray()).ToModel();
        cmd.CommandId.ShouldBe(command.CommandId);
        cmd.Command.ShouldBe("unlock");
        cmd.Deadline.ShouldBe(command.Deadline);
        cmd.Attempt.ShouldBe(2);
        cmd.Priority.ShouldBe(Watchpoint.Integration.Abstractions.Model.CommandPriority.High);
        cmd.Arguments["seconds"].ShouldBe(WpValue.Int(5));

        var failed = ConnectorCommandResult.Failed(Watchpoint.Integration.Abstractions.Model.FailureCategory.DeviceOffline, Watchpoint.Integration.Abstractions.Model.ConnectorMessage.Of("offline", ("device", "door-7")), "E42");
        Proto.CommandResult.Parser.ParseFrom(failed.ToProto().ToByteArray()).ToModel().ShouldBe(failed);
        Proto.CommandResult.Parser.ParseFrom(ConnectorCommandResult.Succeeded().ToProto().ToByteArray()).ToModel().ShouldBe(ConnectorCommandResult.Succeeded());

        var test = new ConnectionTestResult(false, Watchpoint.Integration.Abstractions.Model.FailureCategory.Unreachable, Watchpoint.Integration.Abstractions.Model.ConnectorMessage.Of("noRoute"),
            new Watchpoint.Integration.Abstractions.Model.ServerIdentity("X1", null, "S9", new Dictionary<string, string> { ["fw"] = "3" }));
        var t = Proto.TestResult.Parser.ParseFrom(test.ToProto().ToByteArray()).ToModel();
        t.Failure.ShouldBe(Watchpoint.Integration.Abstractions.Model.FailureCategory.Unreachable);
        t.Message.ShouldBe(test.Message);
        t.Identity!.Model.ShouldBe("X1");
        t.Identity.Version.ShouldBeNull();
        t.Identity.Extra["fw"].ShouldBe("3");
        new ConnectionTestResult(true, null, null, null).ToProto().ToModel().ShouldBe(new ConnectionTestResult(true, null, null, null));

        var item = new Watchpoint.Integration.Abstractions.Features.DiagnosticItem("rtt", Watchpoint.Integration.Abstractions.Model.ConnectorMessage.Of("rtt"), WpValue.Duration(TimeSpan.FromMilliseconds(12)), Watchpoint.Integration.Abstractions.Features.DiagnosticLevel.Warning);
        Proto.DiagnosticItem.Parser.ParseFrom(item.ToProto().ToByteArray()).ToModel().ShouldBe(item);

        var time = new TimeSyncStatus(DateTimeOffset.UnixEpoch.AddDays(1), DateTimeOffset.UnixEpoch.AddDays(2), TimeSpan.FromMilliseconds(3));
        TimeStatus.Parser.ParseFrom(time.ToProto().ToByteArray()).ToModel().ShouldBe(time);

        var lookup = new Watchpoint.Integration.Abstractions.Features.LookupResult(true, new Dictionary<string, WpValue> { ["name"] = WpValue.String("A") });
        Proto.LookupResult.Parser.ParseFrom(lookup.ToProto().ToByteArray()).ToModel().Fields["name"].ShouldBe(WpValue.String("A"));

        var info = new Watchpoint.Integration.Abstractions.Context.ConnectionInfo(Guid.CreateVersion7(), "Main", "watchpoint.simulator", "1.0.0", "sim", "fr-FR");
        Proto.ConnectionInfo.Parser.ParseFrom(info.ToProto().ToByteArray()).ToModel().ShouldBe(info);

        Result.Success().ToProto().ToModel().IsSuccess.ShouldBeTrue();
        Result.Failure(Error.NotFound("x.y", ("id", "1"))).ToProto().ToModel().Error.Code.Value.ShouldBe("x.y");
        Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Degraded.ToProto().ToModel().ShouldBe(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Degraded);
        Watchpoint.Kernel.Values.Quality.Stale.ToProto().ToModel().ShouldBe(Watchpoint.Kernel.Values.Quality.Stale);
        Watchpoint.Kernel.Values.Connectivity.Unknown.ToProto().ToModel().ShouldBe(Watchpoint.Kernel.Values.Connectivity.Unknown);
        ((Watchpoint.Integration.Abstractions.Model.FailureCategory?)null).ToProto().ToModel().ShouldBeNull();
        foreach (var category in Enum.GetValues<Watchpoint.Integration.Abstractions.Model.FailureCategory>())
        {
            ((Watchpoint.Integration.Abstractions.Model.FailureCategory?)category).ToProto().ToModel().ShouldBe(category);
        }
    }
}
