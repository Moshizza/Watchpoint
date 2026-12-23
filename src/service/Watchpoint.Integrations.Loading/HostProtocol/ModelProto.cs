using System.Globalization;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Results;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integrations.HostProtocol;

/// <summary>Conversions between the connector model (INT) and the host link messages (IHO §5).</summary>
public static class ModelProto
{
    /// <summary>Encodes a device key.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The message.</returns>
    public static DeviceKey ToProto(this Model.DeviceKey key) => new() { ServerNativeId = key.ServerNativeId, NativeId = key.NativeId };

    /// <summary>Decodes a device key.</summary>
    /// <param name="key">The message.</param>
    /// <returns>The key.</returns>
    public static Model.DeviceKey ToModel(this DeviceKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(key.ServerNativeId, key.NativeId);
    }

    /// <summary>The server and device an observation is about.</summary>
    /// <param name="item">The observation.</param>
    /// <returns>The native ids (no device: the server itself), or <see langword="null"/> for an inventory change.</returns>
    public static (string Server, string? Device)? Target(this Observation item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.BodyCase switch
        {
            Observation.BodyOneofCase.Property => (item.Property.Device.ServerNativeId, item.Property.Device.NativeId),
            Observation.BodyOneofCase.Event => (item.Event.Device.ServerNativeId, item.Event.Device.NativeId),
            Observation.BodyOneofCase.DeviceHealth => (item.DeviceHealth.Device.ServerNativeId, item.DeviceHealth.Device.NativeId),
            Observation.BodyOneofCase.ServerHealth => (item.ServerHealth.ServerNativeId, null),
            Observation.BodyOneofCase.ServerProperty => (item.ServerProperty.ServerNativeId, null),
            _ => null,
        };
    }

    /// <summary>Encodes a device handle.</summary>
    /// <param name="handle">The handle.</param>
    /// <returns>The message.</returns>
    public static DeviceHandle ToProto(this Model.DeviceHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return new()
        {
            Key = handle.Key.ToProto(),
            TypeId = handle.TypeId,
            TypeVersion = handle.TypeVersion,
            Attributes = WpValueProto.ToProto(handle.Attributes),
            UnsupportedOptionalCapabilities = { handle.UnsupportedOptionalCapabilities },
        };
    }

    /// <summary>Decodes a device handle.</summary>
    /// <param name="handle">The message.</param>
    /// <returns>The handle.</returns>
    public static Model.DeviceHandle ToModel(this DeviceHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return new(handle.Key.ToModel(), handle.TypeId, handle.TypeVersion, handle.Attributes.ToWpValues(), [.. handle.UnsupportedOptionalCapabilities]);
    }

    /// <summary>Encodes a connector message.</summary>
    /// <param name="message">The message, or <see langword="null"/>.</param>
    /// <returns>The protobuf message, or <see langword="null"/>.</returns>
    public static ConnectorMessage? ToProto(this Model.ConnectorMessage? message) =>
        message is null ? null : new ConnectorMessage { Key = message.Key, Args = ErrorProto.ToProto(message.Args) };

    /// <summary>Decodes a connector message.</summary>
    /// <param name="message">The protobuf message, or <see langword="null"/>.</param>
    /// <returns>The message, or <see langword="null"/>.</returns>
    public static Model.ConnectorMessage? ToModel(this ConnectorMessage? message) =>
        message is null ? null : new Model.ConnectorMessage(message.Key, message.Args.ToArgs());

    /// <summary>Encodes a failure category (<see langword="null"/> is unspecified).</summary>
    /// <param name="failure">The category.</param>
    /// <returns>The protobuf value.</returns>
    public static FailureCategory ToProto(this Model.FailureCategory? failure) => failure is { } f ? (FailureCategory)((int)f + 1) : FailureCategory.Unspecified;

    /// <summary>Decodes a failure category.</summary>
    /// <param name="failure">The protobuf value.</param>
    /// <returns>The category, or <see langword="null"/> when unspecified or unknown.</returns>
    public static Model.FailureCategory? ToModel(this FailureCategory failure) =>
        failure != FailureCategory.Unspecified && Enum.IsDefined((Model.FailureCategory)((int)failure - 1)) ? (Model.FailureCategory)((int)failure - 1) : null;

    /// <summary>Encodes a test result.</summary>
    /// <param name="result">The result.</param>
    /// <returns>The message.</returns>
    public static TestResult ToProto(this ConnectionTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var message = new TestResult { Success = result.Success, Failure = result.Failure.ToProto(), Message = result.Message.ToProto() };
        if (result.Identity is { } identity)
        {
            message.Identity = new ServerIdentity();
            foreach (var (key, value) in identity.Extra)
            {
                message.Identity.Extra[key] = value;
            }

            if (identity.Model is not null)
            {
                message.Identity.Model = identity.Model;
            }

            if (identity.Version is not null)
            {
                message.Identity.Version = identity.Version;
            }

            if (identity.Serial is not null)
            {
                message.Identity.Serial = identity.Serial;
            }
        }

        return message;
    }

    /// <summary>Decodes a test result.</summary>
    /// <param name="result">The message.</param>
    /// <returns>The result.</returns>
    public static ConnectionTestResult ToModel(this TestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var identity = result.Identity is { } i
            ? new Model.ServerIdentity(i.HasModel ? i.Model : null, i.HasVersion ? i.Version : null, i.HasSerial ? i.Serial : null, new Dictionary<string, string>(i.Extra, StringComparer.Ordinal))
            : null;
        return new ConnectionTestResult(result.Success, result.Failure.ToModel(), result.Message.ToModel(), identity);
    }

    /// <summary>Encodes an inventory.</summary>
    /// <param name="snapshot">The inventory.</param>
    /// <returns>The message.</returns>
    public static Inventory ToProto(this InventorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var message = new Inventory { IsComplete = snapshot.IsComplete };
        foreach (var server in snapshot.Servers)
        {
            var item = new InventoryServer
            {
                NativeId = server.NativeId,
                TypeId = server.TypeId,
                TypeVersion = server.TypeVersion,
                VendorName = server.VendorName,
                VendorAttributes = WpValueProto.ToProto(server.VendorAttributes),
            };
            if (server.ParentNativeId is not null)
            {
                item.ParentNativeId = server.ParentNativeId;
            }

            message.Servers.Add(item);
        }

        foreach (var device in snapshot.Devices)
        {
            var item = new InventoryDevice
            {
                NativeId = device.NativeId,
                ServerNativeId = device.ServerNativeId,
                TypeId = device.TypeId,
                TypeVersion = device.TypeVersion,
                VendorName = device.VendorName,
                VendorAttributes = WpValueProto.ToProto(device.VendorAttributes),
                UnsupportedOptionalCapabilities = { device.UnsupportedOptionalCapabilities },
            };
            if (device.ParentNativeId is not null)
            {
                item.ParentNativeId = device.ParentNativeId;
            }

            foreach (var link in device.Links)
            {
                var proto = new InventoryLink { Kind = link.Kind, ToNativeId = link.ToNativeId };
                if (link.ToServerNativeId is not null)
                {
                    proto.ToServerNativeId = link.ToServerNativeId;
                }

                item.Links.Add(proto);
            }

            message.Devices.Add(item);
        }

        return message;
    }

    /// <summary>Decodes an inventory.</summary>
    /// <param name="inventory">The message.</param>
    /// <returns>The inventory.</returns>
    public static InventorySnapshot ToModel(this Inventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return new InventorySnapshot(
            [.. inventory.Servers.Select(s => new InventoryServerItem(s.NativeId, s.HasParentNativeId ? s.ParentNativeId : null, s.TypeId, s.TypeVersion, s.VendorName, s.VendorAttributes.ToWpValues()))],
            [.. inventory.Devices.Select(d => new InventoryDeviceItem(
                d.NativeId, d.ServerNativeId, d.HasParentNativeId ? d.ParentNativeId : null, d.TypeId, d.TypeVersion, d.VendorName, d.VendorAttributes.ToWpValues(),
                [.. d.UnsupportedOptionalCapabilities], [.. d.Links.Select(l => new InventoryLinkItem(l.Kind, l.ToNativeId, l.HasToServerNativeId ? l.ToServerNativeId : null))]))],
            inventory.IsComplete);
    }

    /// <summary>Encodes a command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>The message.</returns>
    public static Command ToProto(this ConnectorCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return new Command
        {
            CommandId = command.CommandId.ToString("D"),
            Target = command.Target.ToProto(),
            Command_ = command.Command,
            Arguments = WpValueProto.ToProto(command.Arguments),
            DeadlineUs = WpValueProto.ToMicroseconds(command.Deadline),
            Attempt = command.Attempt,
            Priority = (CommandPriority)(int)command.Priority,
        };
    }

    /// <summary>Decodes a command.</summary>
    /// <param name="command">The message.</param>
    /// <returns>The command.</returns>
    public static ConnectorCommand ToModel(this Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return new ConnectorCommand(
            Guid.Parse(command.CommandId, CultureInfo.InvariantCulture), command.Target.ToModel(), command.Command_, command.Arguments.ToWpValues(),
            WpValueProto.FromMicroseconds(command.DeadlineUs), command.Attempt, (Model.CommandPriority)(int)command.Priority);
    }

    /// <summary>Encodes a command result.</summary>
    /// <param name="result">The result.</param>
    /// <returns>The message.</returns>
    public static CommandResult ToProto(this ConnectorCommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var message = new CommandResult { Outcome = (CommandOutcome)(int)result.Outcome, Failure = result.Failure.ToProto(), Message = result.Message.ToProto() };
        if (result.VendorCode is not null)
        {
            message.VendorCode = result.VendorCode;
        }

        if (result.VendorDetail is not null)
        {
            message.VendorDetail = result.VendorDetail;
        }

        return message;
    }

    /// <summary>Decodes a command result.</summary>
    /// <param name="result">The message.</param>
    /// <returns>The result.</returns>
    public static ConnectorCommandResult ToModel(this CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new ConnectorCommandResult(
            (Model.CommandOutcome)(int)result.Outcome, result.Failure.ToModel(), result.Message.ToModel(),
            result.HasVendorCode ? result.VendorCode : null, result.HasVendorDetail ? result.VendorDetail : null);
    }

    /// <summary>Encodes a diagnostic item.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The message.</returns>
    public static DiagnosticItem ToProto(this Integration.Abstractions.Features.DiagnosticItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new DiagnosticItem { Id = item.Id, Label = item.Label.ToProto(), Value = item.Value.ToProto(), Level = (DiagnosticLevel)(int)item.Level };
    }

    /// <summary>Decodes a diagnostic item.</summary>
    /// <param name="item">The message.</param>
    /// <returns>The item.</returns>
    public static Integration.Abstractions.Features.DiagnosticItem ToModel(this DiagnosticItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new Integration.Abstractions.Features.DiagnosticItem(item.Id, item.Label.ToModel()!, item.Value.ToWpValue(), (Integration.Abstractions.Features.DiagnosticLevel)(int)item.Level);
    }

    /// <summary>Encodes a lookup result.</summary>
    /// <param name="result">The result.</param>
    /// <returns>The message.</returns>
    public static LookupResult ToProto(this Integration.Abstractions.Features.LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new LookupResult { Found = result.Found, Fields = WpValueProto.ToProto(result.Fields) };
    }

    /// <summary>Decodes a lookup result.</summary>
    /// <param name="result">The message.</param>
    /// <returns>The result.</returns>
    public static Integration.Abstractions.Features.LookupResult ToModel(this LookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new(result.Found, result.Fields.ToWpValues());
    }

    /// <summary>Encodes a time status.</summary>
    /// <param name="status">The status.</param>
    /// <returns>The message.</returns>
    public static TimeStatus ToProto(this TimeSyncStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var message = new TimeStatus { SystemTimeUs = WpValueProto.ToMicroseconds(status.SystemTime), ReadAtUs = WpValueProto.ToMicroseconds(status.ReadAt) };
        if (status.RoundTrip is { } roundTrip)
        {
            message.RoundTripTicks = roundTrip.Ticks;
        }

        return message;
    }

    /// <summary>Decodes a time status.</summary>
    /// <param name="status">The message.</param>
    /// <returns>The status.</returns>
    public static TimeSyncStatus ToModel(this TimeStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new(WpValueProto.FromMicroseconds(status.SystemTimeUs), WpValueProto.FromMicroseconds(status.ReadAtUs), status.HasRoundTripTicks ? TimeSpan.FromTicks(status.RoundTripTicks) : null);
    }

    /// <summary>Encodes a result.</summary>
    /// <param name="result">The result.</param>
    /// <returns>The message (no error: success).</returns>
    public static ResultValue ToProto(this Result result) => result.IsSuccess ? new ResultValue() : new ResultValue { Error = result.Error.ToProto() };

    /// <summary>Decodes a result.</summary>
    /// <param name="result">The message.</param>
    /// <returns>The result.</returns>
    public static Result ToModel(this ResultValue? result) => result?.Error is { } error ? Result.Failure(error.ToError()) : Result.Success();

    /// <summary>Encodes a quality.</summary>
    /// <param name="quality">The quality.</param>
    /// <returns>The protobuf value.</returns>
    public static Quality ToProto(this Kernel.Values.Quality quality) => (Quality)(int)quality;

    /// <summary>Decodes a quality.</summary>
    /// <param name="quality">The protobuf value.</param>
    /// <returns>The quality.</returns>
    public static Kernel.Values.Quality ToModel(this Quality quality) => (Kernel.Values.Quality)(int)quality;

    /// <summary>Encodes a connectivity.</summary>
    /// <param name="connectivity">The connectivity.</param>
    /// <returns>The protobuf value.</returns>
    public static Connectivity ToProto(this Kernel.Values.Connectivity connectivity) => (Connectivity)(int)connectivity;

    /// <summary>Decodes a connectivity.</summary>
    /// <param name="connectivity">The protobuf value.</param>
    /// <returns>The connectivity.</returns>
    public static Kernel.Values.Connectivity ToModel(this Connectivity connectivity) => (Kernel.Values.Connectivity)(int)connectivity;

    /// <summary>Encodes a connection status.</summary>
    /// <param name="status">The status.</param>
    /// <returns>The protobuf value.</returns>
    public static ConnectionStatus ToProto(this Integration.Abstractions.Context.ConnectionStatus status) => (ConnectionStatus)(int)status;

    /// <summary>Decodes a connection status.</summary>
    /// <param name="status">The protobuf value.</param>
    /// <returns>The status.</returns>
    public static Integration.Abstractions.Context.ConnectionStatus ToModel(this ConnectionStatus status) => (Integration.Abstractions.Context.ConnectionStatus)(int)status;

    /// <summary>Encodes a connection's identity.</summary>
    /// <param name="info">The identity.</param>
    /// <returns>The message.</returns>
    public static ConnectionInfo ToProto(this Integration.Abstractions.Context.ConnectionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new() { Id = info.Id.ToString("D"), Name = info.Name, PackageId = info.PackageId, PackageVersion = info.PackageVersion, ServerType = info.ServerType, Culture = info.Culture };
    }

    /// <summary>Decodes a connection's identity.</summary>
    /// <param name="info">The message.</param>
    /// <returns>The identity.</returns>
    public static Integration.Abstractions.Context.ConnectionInfo ToModel(this ConnectionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new(Guid.Parse(info.Id, CultureInfo.InvariantCulture), info.Name, info.PackageId, info.PackageVersion, info.ServerType, info.Culture);
    }
}
