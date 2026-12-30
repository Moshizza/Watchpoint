using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>
/// Whether the event log servers have a leader (spec CLU §4): only the leader answers this question. Said after <see cref="Grace"/>, which is longer than an
/// election takes.
/// </summary>
/// <param name="factory">What this node's server is.</param>
/// <param name="time">The time.</param>
/// <param name="logger">The logger.</param>
public sealed partial class EventLogLeaderWatch(NatsProcessSpecFactory factory, TimeProvider time, ILogger<EventLogLeaderWatch> logger)
    : BackgroundService, IEventLogLeader
{
    /// <summary>How long there may be no answer before it is said.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(2);
    private readonly Lock _gate = new();
    private DateTimeOffset _heardAt = time.GetUtcNow();
    private long _heard = time.GetTimestamp();
    private bool _said;

    /// <inheritdoc />
    public DateTimeOffset? MissingSince
    {
        get
        {
            lock (_gate)
            {
                return time.GetElapsedTime(_heard) >= Grace ? _heardAt : null;
            }
        }
    }

    /// <summary>Asks once, and says what changed.</summary>
    /// <param name="question">Ends when the leader answers; throws or waits when there is none.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that ends with the answer, or without one after 2 s.</returns>
    internal async Task CheckAsync(Func<CancellationToken, Task> question, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(_timeout, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await question(either.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _heard = time.GetTimestamp();
                _heardAt = time.GetUtcNow();
            }

            if (_said)
            {
                _said = false;
                LogBack(logger);
            }
        }
#pragma warning disable CA1031 // Whatever it is: there was no answer of a leader.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            if (!_said && MissingSince is { } since)
            {
                _said = true;
                LogMissing(logger, since, ex.Message);
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var api = new JetStreamApi(factory.Endpoint(), "watchpoint-log-leader");
        try
        {
            while (true)
            {
                await CheckAsync(ct => api.RequestAsync("$JS.API.INFO", [], _timeout, ct), stoppingToken).ConfigureAwait(false);
                await Task.Delay(_interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    [LoggerMessage(EventId = 1187, Level = LogLevel.Error,
        Message = "The event log servers have no leader since {Since}: too few of them answer. What runs goes on; work that has to start anew does not ({Reason})")]
    private static partial void LogMissing(ILogger logger, DateTimeOffset since, string reason);

    [LoggerMessage(EventId = 1188, Level = LogLevel.Information, Message = "The event log servers have a leader again")]
    private static partial void LogBack(ILogger logger);
}
