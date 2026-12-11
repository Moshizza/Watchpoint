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
}
