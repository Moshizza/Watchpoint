using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>
/// The quorum of this node (spec CLU §4): it has quorum while its writes to the cluster KV succeed. Without a successful
/// write for <see cref="ClusterSettings.QuorumLossTimeout"/> it is isolated: every lease is dropped (all owned work stops),
/// commands and changes are refused with <c>cluster.no_quorum</c>. The next successful write ends the isolation.
/// </summary>
internal sealed class QuorumMonitor
{
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private DateTimeOffset _lastSuccess;
    private bool _hasQuorum = true;

    public QuorumMonitor(ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _settings = settings;
        _time = time;
        _logger = logger;
        _lastSuccess = time.GetUtcNow();
    }

    /// <summary>Raised when the quorum is lost (<see langword="false"/>) or regained.</summary>
    public event Action<bool>? Changed;

    /// <summary>Gets a value indicating whether this node has quorum.</summary>
    public bool HasQuorum
    {
        get
        {
            lock (_gate)
            {
                return _hasQuorum;
            }
        }
    }

    /// <summary>Gets the time of the last successful write.</summary>
    public DateTimeOffset LastSuccess
    {
        get
        {
            lock (_gate)
            {
                return _lastSuccess;
            }
        }
    }

    /// <summary>
    /// A write to the cluster KV was acknowledged. A compare-and-set conflict is not one: an isolated stream leader answers it
    /// without a majority (T9.02c).
    /// </summary>
    public void ReportSuccess()
    {
        bool regained;
        lock (_gate)
        {
            _lastSuccess = _time.GetUtcNow();
            regained = !_hasQuorum;
            _hasQuorum = true;
        }

        if (regained)
        {
            ClusterLog.QuorumRegained(_logger);
            Changed?.Invoke(true);
        }
    }

    /// <summary>A write failed because the store did not answer.</summary>
    public void ReportFailure() => Check();

    /// <summary>Isolates the node when no write succeeded for the quorum loss timeout.</summary>
    public void Check()
    {
        bool lost;
        lock (_gate)
        {
            lost = _hasQuorum && _time.GetUtcNow() - _lastSuccess >= _settings.QuorumLossTimeout;
            if (lost)
            {
                _hasQuorum = false;
            }
        }

        if (lost)
        {
            ClusterLog.QuorumLost(_logger);
            Changed?.Invoke(false);
        }
    }
}
