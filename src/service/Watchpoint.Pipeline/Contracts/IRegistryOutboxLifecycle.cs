namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Starts and stops the registry outbox publisher (spec PIP §5.5). The host calls <see cref="StartAsync"/> in
/// start-up phase <c>Runtime</c>, after storage migrations have created <c>wp_registry.outbox</c> (phase
/// <c>Schema</c>), and <see cref="StopAsync"/> at shutdown. Not started automatically as a hosted service: starting
/// it before migrations run makes every poll fail with <c>42P01</c> until they do (1614).
/// </summary>
public interface IRegistryOutboxLifecycle
{
    /// <summary>Starts publishing the registry's outbox to the log.</summary>
    /// <param name="ct">The cancellation token.</param>
    Task StartAsync(CancellationToken ct);

    /// <summary>Stops the publisher.</summary>
    /// <param name="ct">The cancellation token.</param>
    Task StopAsync(CancellationToken ct);
}
