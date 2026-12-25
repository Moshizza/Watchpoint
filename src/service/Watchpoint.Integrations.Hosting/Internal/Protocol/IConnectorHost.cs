namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>The host a connector proxy runs in (an isolated host process, or a remote host): its session and supervision.</summary>
internal interface IConnectorHost
{
    /// <summary>Gets the host id.</summary>
    string Id { get; }

    /// <summary>The host's open session: starts an isolated host when needed and waits for it; a remote host must be connected.</summary>
    /// <exception cref="HostLinkException">The host cannot be reached.</exception>
    Task<NodeHostSession> GetSessionAsync(CancellationToken ct);

    /// <summary>An instance runs in this host from now on.</summary>
    void Attach(RemoteConnector instance);

    /// <summary>The instance is disposed.</summary>
    void Detach(RemoteConnector instance);

    /// <summary>An instance stopped answering (consecutive timeouts): the host is restarted (isolated) or its session renewed (remote).</summary>
    void ReportHung(string reason);

    /// <summary>Ends an instance that does not end by itself (<see cref="Contracts.IHostedInstance.AbandonAsync"/>).</summary>
    /// <param name="instance">The instance; detached from now on.</param>
    /// <param name="session">The session of the process it runs in, if it ran in one.</param>
    /// <returns>Whether the instance is certainly gone.</returns>
    Task<bool> AbandonAsync(RemoteConnector instance, NodeHostSession? session);

    /// <summary>Gets whether the host ends abandoned instances on request (<c>Request.end_instance</c>).</summary>
    bool EndsInstances => false;

    /// <summary>Asks for the ends the host still owes an answer to, before <paramref name="instance"/> is initialized.</summary>
    /// <returns>Whether an earlier instance of the connection, said to maybe run, is now known to be gone.</returns>
    /// <exception cref="HostLinkException">The host is restarting or cannot be reached.</exception>
    Task<bool> SettleAsync(RemoteConnector instance, NodeHostSession session) => Task.FromResult(false);

    /// <summary>The host would not initialize <paramref name="instance"/> beside an earlier one that did not end: asks it to end that one.</summary>
    /// <returns>Whether it is gone.</returns>
    /// <exception cref="HostLinkException">The host is restarting or cannot be reached.</exception>
    Task<bool> EndPredecessorAsync(RemoteConnector instance, string predecessorId, NodeHostSession session) => Task.FromResult(false);
}
