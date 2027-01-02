using System.Text.Json;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// Manages connections: configuration, secrets, lifecycle and inventory (spec IRT §7). Lifecycle operations are
/// serialised per connection and never wait on connector code longer than the runtime's timeouts.
/// </summary>
public interface IConnectionManager
{
    /// <summary>Lists the connections.</summary>
    /// <returns>The connections.</returns>
    IReadOnlyList<Connection> List();

    /// <summary>Gets a connection.</summary>
    /// <param name="id">The connection.</param>
    /// <returns>The connection, or <c>irt.connection.not_found</c>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec IRT §7.1.")]
    Result<Connection> Get(ConnectionId id);

    /// <summary>Gets the live status of a connection (a deleted or unknown connection reads as <see cref="ConnectionState.Disabled"/>).</summary>
    /// <param name="id">The connection.</param>
    /// <returns>The status.</returns>
    ConnectionStatus GetStatus(ConnectionId id);

    /// <summary>Creates a connection: validates it, stores its secrets in the vault and starts it when <see cref="NewConnection.StartNow"/>.</summary>
    /// <param name="request">The connection.</param>
    /// <param name="ctx">Who and why.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The new connection id, or the validation errors.</returns>
    Task<Result<ConnectionId>> CreateAsync(NewConnection request, ChangeContext ctx, CancellationToken ct);

    /// <summary>Updates a connection atomically; a running connector restarts with the new settings and secrets.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="update">The change.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <param name="ctx">Who and why.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, the validation errors, or <c>common.version.conflict</c>.</returns>
    Task<Result> UpdateAsync(ConnectionId id, ConnectionUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct);

    /// <summary>Stops and deletes a connection with its secrets, its servers and its devices.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="deleteDevices">Whether its servers and devices may go; without that a connection that has any is not deleted.</param>
    /// <param name="ctx">Who and why.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, <c>irt.connection.not_found</c> or <c>irt.connection.not_empty</c>.</returns>
    Task<Result> DeleteAsync(ConnectionId id, bool deleteDevices, ChangeContext ctx, CancellationToken ct);

    /// <summary>Enables a connection and starts it (it also clears a fault without automatic restart).</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ctx">Who does it.</param>
    /// <param name="ct">Cancels the wait (not the start).</param>
    /// <returns>Success or <c>irt.connection.not_found</c>.</returns>
    Task<Result> StartAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct);

    /// <summary>Disables a connection and waits until its connector is stopped (or abandoned after the stop timeout).</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ctx">Who does it.</param>
    /// <param name="ct">Cancels the wait (not the stop).</param>
    /// <returns>Success or <c>irt.connection.not_found</c>.</returns>
    Task<Result> StopAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct);

    /// <summary>Restarts an enabled connection with a new connector instance.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ctx">Who does it.</param>
    /// <param name="ct">Cancels the wait (not the restart).</param>
    /// <returns>Success, <c>irt.connection.not_found</c> or <c>irt.connection.not_running</c> for a disabled connection.</returns>
    Task<Result> RestartAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct);

    /// <summary>Tests unsaved settings on a separate connector instance (never started), within 30 s.</summary>
    /// <param name="request">The settings to test.</param>
    /// <param name="ct">Cancels the test.</param>
    /// <returns>The test result (validation problems are failed results with category <see cref="FailureCategory.InvalidSettings"/>).</returns>
    Task<ConnectionTestResult> TestAsync(TestConnectionRequest request, CancellationToken ct);

    /// <summary>Discovers the inventory of a running connection (<see cref="IDiscovery"/>, or <c>DescribeAsync</c> without it).</summary>
    /// <param name="id">The connection.</param>
    /// <param name="progress">Receives the progress.</param>
    /// <param name="ct">Cancels the discovery.</param>
    /// <returns>The inventory, or <c>irt.connection.not_running</c>.</returns>
    Task<Result<InventorySnapshot>> DiscoverAsync(ConnectionId id, IProgress<DiscoveryProgress>? progress, CancellationToken ct);

    /// <summary>Describes the inventory of a running connection and reconciles it with the registry now.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The reconciliation result, or <c>irt.connection.not_running</c>.</returns>
    Task<Result<ReconciliationResult>> DescribeAndReconcileAsync(ConnectionId id, CancellationToken ct);

    /// <summary>Enables protocol trace logging of a connection for a while (at most one hour).</summary>
    /// <param name="id">The connection.</param>
    /// <param name="duration">How long; zero disables the trace.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, <c>irt.connection.not_found</c> or a validation error.</returns>
    Task<Result> SetProtocolTraceAsync(ConnectionId id, TimeSpan duration, CancellationToken ct);

    /// <summary>What a connection's connector logged while its protocol trace was on, as text (spec IRT §8): masked, bounded, from memory.</summary>
    /// <param name="id">The connection.</param>
    /// <returns>The text (a header alone when there is nothing), or <c>irt.connection.not_found</c>.</returns>
    Result<string> GetProtocolTrace(ConnectionId id);

    /// <summary>The diagnostic actions the manifest declares for a connection's connector (SCM §5.3), running or not.</summary>
    /// <param name="id">The connection.</param>
    /// <returns>The actions in the manifest's order, <c>irt.connection.not_found</c> or <c>irt.package.not_found</c>.</returns>
    Result<IReadOnlyList<ConnectorDiagnosticAction>> GetDiagnosticActions(ConnectionId id);

    /// <summary>Lists the state timeline of a connection.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="from">The earliest time (inclusive).</param>
    /// <param name="until">The latest time (exclusive).</param>
    /// <param name="ct">Cancels the query.</param>
    /// <returns>The events in time order.</returns>
    Task<IReadOnlyList<ConnectionEvent>> GetEventsAsync(ConnectionId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);

    /// <summary>Gets the diagnostics of a running connector that implements <see cref="IDiagnostics"/>.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The items, <c>irt.connection.not_running</c>, or <c>irt.connection.not_supported</c>.</returns>
    Task<Result<IReadOnlyList<DiagnosticItem>>> GetDiagnosticsAsync(ConnectionId id, CancellationToken ct);

    /// <summary>
    /// Runs a diagnostic action of a running connector that implements <see cref="IDiagnostics"/>, within
    /// <see cref="ConnectionsOptions.DiagnosticActionTimeout"/>. Only an action the manifest declares runs, with arguments its
    /// parameter schema accepts (defaults filled in) and, when it writes to a device, only confirmed. Every run is audited
    /// (<c>integrations.diagnosticActionRun</c>).
    /// </summary>
    /// <param name="id">The connection.</param>
    /// <param name="actionId">The action id of the connector.</param>
    /// <param name="args">The action arguments (a JSON object).</param>
    /// <param name="confirmed">Whether the user confirmed that the action changes a device.</param>
    /// <param name="context">Who runs it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The connector's message, its refusal, <c>irt.connection.not_running</c>, <c>irt.connection.not_supported</c>,
    /// <c>irt.connection.action_unknown</c>, <c>irt.connection.confirmation_required</c>, or a validation error with paths under <c>/args</c>.
    /// </returns>
    Task<Result<ConnectorMessage>> RunDiagnosticActionAsync(ConnectionId id, string actionId, JsonElement args, bool confirmed, ChangeContext context, CancellationToken ct);

    /// <summary>Raised after every state change, in order per connection.</summary>
    event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;
}

/// <summary>Executes commands on connectors (used by CMD, spec IRT §7.5). Never throws for connector failures.</summary>
public interface IConnectionCommandChannel
{
    /// <summary>Executes a command; it is cancelled at its deadline.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result: <see cref="FailureCategory.ConnectionDown"/> when not connected, <see cref="FailureCategory.Timeout"/> at the deadline.</returns>
    ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, CancellationToken ct);

    /// <summary>Executes commands as one batch when the connector supports it, one by one otherwise.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="commands">The commands.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>One result per command, in order.</returns>
    ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, CancellationToken ct);

    /// <summary>
    /// Executes a command fenced by the connection's lease token (spec CLU §5): in a cluster the call is refused
    /// (<see cref="FailureCategory.ConnectionDown"/>, message <c>cluster.fence.stale_token</c>) unless this node holds the
    /// connection's lease with exactly that token. On a single node the token is ignored.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="command">The command.</param>
    /// <param name="fencingToken">The lease token the dispatcher read (<see cref="Kernel.Cluster.IWorkOwnership.ConnectionFence"/>).</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result.</returns>
    ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, CancellationToken ct) =>
        ExecuteAsync(connection, command, ct);

    /// <summary>Executes a command <c>ptz.*</c>, fenced as <see cref="ExecuteAsync(ConnectionId, ConnectorCommand, ulong?, CancellationToken)"/>, when the caller has the camera or gets it (spec VID §7).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="command">The command.</param>
    /// <param name="fencingToken">The lease token the dispatcher read.</param>
    /// <param name="caller">Who moves the camera.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result, or <see cref="PtzErrors.Locked"/> when somebody else has the camera.</returns>
    Task<Result<ConnectorCommandResult>> MoveCameraAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, PtzCaller caller, CancellationToken ct);

    /// <summary>Executes a batch fenced by the connection's lease token, as <see cref="ExecuteAsync(ConnectionId, ConnectorCommand, ulong?, CancellationToken)"/>.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="commands">The commands.</param>
    /// <param name="fencingToken">The lease token the dispatcher read.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>One result per command, in order.</returns>
    ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(
        ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, ulong? fencingToken, CancellationToken ct) =>
        ExecuteBatchAsync(connection, commands, ct);

    /// <summary>Tells whether the running connector of a connection executes batches.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns><see langword="true"/> when it implements <see cref="IBatchCommandExecutor"/>.</returns>
    bool SupportsBatch(ConnectionId connection);
}

/// <summary>What becomes of a picture on the node that has it (spec VID §5): pictures do not travel between the nodes.</summary>
public interface IVideoPictures
{
    /// <summary>Stores the picture of a call.</summary>
    /// <param name="answer">The answer of the provider, a picture or a refusal; read with <see cref="Loading.Video.VideoCalls.PictureOf"/>.</param>
    /// <param name="note">What the asking node said about it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The id of the file, or why there is none.</returns>
    Task<Result<FileId>> StoreAsync(Loading.Video.VideoMessage answer, System.Text.Json.JsonElement note, CancellationToken ct);
}

/// <summary>The video calls of running connections (spec IRT §7.1, VID §5), used by the video module on the node that runs the connection.</summary>
public interface IConnectionVideoChannel
{
    /// <summary>How long a connector has for one call.</summary>
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Runs a call on the video provider of a connection. A provider that does not answer in time is a refused call, not a fault of the connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="request">The call, encoded by <see cref="Loading.Video.VideoCalls"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer; <c>video.camera.no_provider</c> when the connector has no video.</returns>
    Task<Result<Loading.Video.VideoMessage>> CallAsync(ConnectionId connection, Loading.Video.VideoMessage request, CancellationToken ct);

    /// <summary>Runs a call whose answer is a picture, and has it stored by the node that runs the connection (<see cref="IVideoPictures"/>).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="request">The call.</param>
    /// <param name="note">What to say about it to <see cref="IVideoPictures"/> there.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The id of the file, or why there is none.</returns>
    Task<Result<FileId>> StoreAsync(ConnectionId connection, Loading.Video.VideoMessage request, System.Text.Json.JsonElement note, CancellationToken ct);
}

/// <summary>Admission of a new connection by the licence (LIC §10); existing connections are never asked.</summary>
public interface IConnectionAdmission
{
    /// <summary>Checks that a connection on this package may be created.</summary>
    /// <param name="package">The package.</param>
    /// <param name="serverType">The server type.</param>
    /// <returns>Success or the refusal.</returns>
    Result Admit(PackageInfo package, string serverType);
}

/// <summary>Admission of one more remote host by the licence (LIC §10); those that are paired are never asked.</summary>
public interface IRemoteHostAdmission
{
    /// <summary>Checks that one more remote host may be used.</summary>
    /// <param name="inUse">The remote hosts that are switched on now.</param>
    /// <returns>Success or the refusal.</returns>
    Result Admit(int inUse);
}

/// <summary>Start and stop of the connections, called by the host's start-up and shutdown tasks.</summary>
public interface IConnectionsLifecycle
{
    /// <summary>Gets a value indicating whether the stored connections are loaded: before, the manager does not know them.</summary>
    bool Loaded { get; }

    /// <summary>Loads the stored connections (phase <c>Catalogue</c>, after the package scan); idempotent.</summary>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>A task.</returns>
    Task LoadAsync(CancellationToken ct);

    /// <summary>Starts the enabled connections, <c>Connections:StartStagger</c> apart, and the watchdog (phase <c>Connections</c>).</summary>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>A task completing once the starts are scheduled.</returns>
    Task ActivateAsync(CancellationToken ct);

    /// <summary>Stops every connector (node shutdown); the connections stay enabled.</summary>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>A task completing when the connectors are stopped or abandoned.</returns>
    Task StopAllAsync(CancellationToken ct);
}
