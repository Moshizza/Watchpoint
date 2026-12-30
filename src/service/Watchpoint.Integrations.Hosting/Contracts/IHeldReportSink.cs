namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// A node-side observation sink that holds reports whose target is not imported yet (IRT §7.4) and tells which ones: the
/// node acknowledges a host's batch at once and names the held items apart (IHO §5.3), so one unknown device never delays
/// the others. Only the node's remote connector proxy calls this.
/// </summary>
public interface IHeldReportSink
{
    /// <summary>Gets how many reports were held since the sink exists. A report that raises it is held (never missed; another
    /// thread's report can raise it too, which only costs a needless <see cref="SettleAsync"/>).</summary>
    long HeldTotal { get; }

    /// <summary>Makes one report under an id given by the host: the same report sent again has the same id, and the event log
    /// drops the copy (IHO §10).</summary>
    /// <param name="id">The observation id.</param>
    /// <param name="report">Calls one <c>Report*</c> method of this sink.</param>
    void ReportAs(Guid id, Action report);

    /// <summary>Counts reports the connector made that its host lost before they reached the node (IHO §5.3): they are rejected
    /// for the connection, and its health and the log say so.</summary>
    /// <param name="count">How many.</param>
    void CountLost(long count);

    /// <summary>
    /// Whether reports of the target are still on their way to the event log. After a flush these are first states, which a flush
    /// does not wait for (IRT §8.3), and in a cluster those whose partition waits for its next owner (PIP §8.1): they are named
    /// apart as well.
    /// </summary>
    /// <param name="serverNativeId">The server.</param>
    /// <param name="deviceNativeId">The device, or <see langword="null"/> for reports about the server itself.</param>
    /// <returns><see langword="true"/> when at least one is.</returns>
    bool IsOnItsWay(string serverNativeId, string? deviceNativeId);

    /// <summary>
    /// Completes when no report of the target made before the call is held any more and those delivered meanwhile are durable.
    /// </summary>
    /// <param name="serverNativeId">The server.</param>
    /// <param name="deviceNativeId">The device, or <see langword="null"/> for reports about the server itself.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The wait.</returns>
    /// <exception cref="OperationCanceledException">The sink closed first: the reports were dropped.</exception>
    Task SettleAsync(string serverNativeId, string? deviceNativeId, CancellationToken ct);
}
