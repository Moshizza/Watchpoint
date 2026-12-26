using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Ptz;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>Moving the cameras of the connections of this node (spec VID §7): by hand and by command through the same lock.</summary>
internal sealed partial class ConnectionManager
{
    /// <summary>Moves a camera for whoever asked on any node.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="caller">Who asks.</param>
    /// <param name="lease">The lease of the connection as the asking node knows it: a move that was meant for another owner is not done.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, the lock, or what the connector says.</returns>
    internal async Task<Result> MoveAsync(ConnectionId connection, DeviceKey camera, PtzOperation operation, PtzCaller caller, ulong? lease, CancellationToken ct)
    {
        if (IsStale(connection, lease) is not null)
        {
            return IntegrationErrors.NotRunning(connection, "elsewhere");
        }

        var ran = await _ptz.RunAsync(connection, camera, caller, operation, MoveIt, ct).ConfigureAwait(false);
        return await TellAsync(connection, camera, caller, ran).ConfigureAwait(false);

        // Also the stop that nobody asked for: it comes later, when the connection may have moved.
        async Task<Result> MoveIt(PtzOperation what, CancellationToken token) =>
            !_ownership.OwnsConnection(connection)
                ? IntegrationErrors.NotRunning(connection, "elsewhere")
                : await VideoCalls.Remote(async (call, t) =>
                {
                    var answer = await CallProviderAsync(connection, call, t).ConfigureAwait(false);
                    return answer.TryGetValue(out var message, out var refused) ? message : VideoCalls.Refuse(refused);
                }).PtzAsync(new DeviceHandle(camera, string.Empty, string.Empty, new Dictionary<string, WpValue>(), []), what, token).ConfigureAwait(false);
    }

    internal Task EndMoveAsync(ConnectionId connection, DeviceKey camera, Guid source) => _ptz.EndAsync(connection, camera, source);

    internal Task LetGoAsync(ConnectionId connection, DeviceKey camera, Guid holder) => _ptz.LetGoAsync(connection, camera, holder);

    internal PtzState CameraState(ConnectionId connection, DeviceKey camera) => _ptz.StateOf(connection, camera);

    public async Task<Result<ConnectorCommandResult>> MoveCameraAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, PtzCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(caller);
        if (IsStale(connection, fencingToken) is { } stale)
        {
            return stale;
        }

        // The lock only needs to know that the camera goes somewhere and stops there by itself; what it does is the command's.
        ConnectorCommandResult? result = null;
        var ran = await _ptz.RunAsync(connection, command.Target.Key, caller, new PtzOperation.Home(), async (_, token) =>
        {
            result = await ExecuteAsync(connection, command, token).ConfigureAwait(false);
            return result.Outcome == CommandOutcome.Succeeded ? Result.Success() : VideoProviderErrors.SourceFailedError();
        }, ct).ConfigureAwait(false);
        var told = await TellAsync(connection, command.Target.Key, caller, ran).ConfigureAwait(false);

        if (result is not null)
        {
            return result;
        }

        // Nothing ran: refused, or an attempt that a later one overtook.
        return told.IsSuccess ? ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("deadlineExceeded")) : told.Error;
    }

    /// <summary>One record for each new holder, and one for each person they kept from it: not one for each move.</summary>
    private async Task<Result> TellAsync(ConnectionId connection, DeviceKey camera, PtzCaller caller, Result<PtzOutcome> ran)
    {
        if (!ran.TryGetValue(out var outcome, out var error))
        {
            return error;
        }

        if (outcome.Taken)
        {
            IntegrationLog.CameraTaken(_logger, connection.Value, camera.NativeId, caller.Id, caller.Priority);
        }

        if (_audit is not null && (outcome.Taken || outcome.FirstRefusal))
        {
            var details = new Dictionary<string, object?> { ["priority"] = caller.Priority };
            if (outcome.From is { } loser)
            {
                (details["from"], details["fromId"]) = (loser.Name, loser.Id);
            }

            if (outcome.Refused is { } refused)
            {
                details["by"] = refused.Args["by"];
            }

            var action = outcome.Taken ? "video.ptzTaken" : "video.ptzRefused";
            try
            {
                await _audit.WriteAsync(new AuditRecord(new AuditAction(action), outcome.Taken ? AuditOutcome.Success : AuditOutcome.Denied,
                    caller.Actor, [CameraOf(connection, camera)], null, JsonSerializer.SerializeToElement(details)), CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The camera has moved, or was refused: that is what the caller has to hear. The sink fails only when its queue is full and its file cannot be written.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                IntegrationLog.CameraNotAudited(_logger, action, connection.Value, camera.NativeId, caller.Id, ex.GetType().Name);
            }
        }

        return outcome.Refused is { } no ? no : Result.Success();
    }

    private AuditObjectRef CameraOf(ConnectionId connection, DeviceKey camera) =>
        _registry.GetServersOfConnection(connection).FirstOrDefault(s => s.NativeId == camera.ServerNativeId) is { } server
        && _registry.FindDeviceByNativeId(server.Id, camera.NativeId).TryGetValue(out var device, out _)
            ? new AuditObjectRef("registry.device", device.Id.Value, device.DisplayName?.Default ?? device.VendorName)
            : new AuditObjectRef("integrations.connection", connection.Value, camera.NativeId);
}
