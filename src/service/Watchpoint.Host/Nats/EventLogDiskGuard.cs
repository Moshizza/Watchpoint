namespace Watchpoint.Host.Nats;

/// <summary>Why the event log of this node does not write.</summary>
/// <param name="Full">Whether the disk is full; otherwise it does not write for another reason.</param>
/// <param name="Words">The words of the server.</param>
/// <param name="Since">Since when.</param>
public sealed record EventLogDiskProblem(bool Full, string Words, DateTimeOffset Since);

/// <summary>
/// Lets the bundled server write again after a full disk (spec HST §7.5, #868). A stream whose write failed once stays silent, also when there is space
/// again, until the server is restarted. A margin on the disk is given back first, so that the server writes again at once and what happens is recorded.
/// </summary>
/// <param name="disk">The disk and the server.</param>
/// <param name="time">The time.</param>
/// <param name="logger">The logger.</param>
public sealed partial class EventLogDiskGuard(IEventLogDisk disk, TimeProvider time, ILogger<EventLogDiskGuard> logger) : BackgroundService
{
    private const long Megabyte = 1024 * 1024;

    /// <summary>What must be free for a restart that helps; less where the margin is small.</summary>
    private const long RestartBytes = 256 * Megabyte;

    /// <summary>What must be free besides the margin before it is made again.</summary>
    private const long SpareBytes = 1024 * Megabyte;

    /// <summary>Restarts with enough room and without a known cause: the disk may have been full a moment ago, or it may be broken.</summary>
    private const int MostBlindRestarts = 3;

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _firstPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _longestPause = TimeSpan.FromMinutes(30);

    private volatile EventLogDiskProblem? _problem;
    private TimeSpan _pause = _firstPause;
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private bool _saidWaiting;
    private bool _saidNoMargin;
    private int _blindRestarts;

    /// <summary>Whether the last look found the store of the server switched off, with room on the disk.</summary>
    private bool _switchedOff;

    /// <summary>When the server wrote again after a full disk, in ticks.</summary>
    private long _wroteAgain;

    /// <summary>Gets why the log does not write; <see langword="null"/>: it writes.</summary>
    public EventLogDiskProblem? Problem => _problem;

    /// <summary>Gets a value indicating whether the margin is missing: the next full disk stops the log.</summary>
    public bool MarginMissing => disk.NotMeasured is not null || (disk.MarginBytes > 0 && !disk.HasMargin);

    /// <summary>
    /// Whether the full disk is why a stream refuses records since <paramref name="since"/>, also when <see cref="Problem"/> says nothing: the guard looks only
    /// every few seconds, and a server that writes again on the room of the margin has not taken a record of that stream yet.
    /// </summary>
    /// <param name="since">When the stream refused the first record.</param>
    /// <returns>Whether it is the full disk.</returns>
    public bool IsFullSince(DateTimeOffset since) =>
        disk.FreeBytes < Needed || (disk.MarginBytes > 0 && !disk.HasMargin && since.UtcTicks <= Interlocked.Read(ref _wroteAgain));

    /// <summary>Gets the bytes that are free; <see langword="null"/>: nobody knows.</summary>
    public long? FreeBytes => disk.FreeBytes is < long.MaxValue and var free ? free : null;

    /// <summary>Makes the margin before the server starts, or gives it back when the server would not find room to start.</summary>
    public void Prepare()
    {
        try
        {
            disk.Tidy();
            if (disk.NotMeasured is { } why)
            {
                SayNoMargin(why);
            }
            else if (disk.HasMargin && disk.FreeBytes < Needed)
            {
                GiveBack();
            }
            else
            {
                Restore();
            }
        }
#pragma warning disable CA1031 // Whatever it is: without a margin the node starts all the same.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SayNoMargin(ex);
        }
    }

    private long Needed => disk.MarginBytes is > 0 and var margin ? Math.Min(RestartBytes, margin / 2) : RestartBytes;

    /// <summary>One look.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal async Task LookAsync(CancellationToken ct)
    {
        var writing = await disk.AskAsync(ct).ConfigureAwait(false);
        if (!writing.Answered)
        {
            _switchedOff = false;
            return;
        }

        var now = time.GetUtcNow();
        if (writing.WriteError is not { } words)
        {
            _switchedOff = false;
            Writes(now);
            return;
        }

        // The free space too: a member of a cluster does not name the cause.
        var full = EventLogDisk.IsFull(words) || _problem?.Full == true || disk.FreeBytes < Needed;

        // A server that starts says the same for a moment: only one that says it at the next look too is meant.
        var again = _switchedOff;
        _switchedOff = !full && EventLogDisk.IsSwitchedOff(words);
        if (_switchedOff && !again)
        {
            return;
        }

        if (_problem is not { } problem || problem.Full != full)
        {
            _problem = new EventLogDiskProblem(full, words, _problem?.Since ?? now);
            _saidWaiting = false;
            LogDoesNotWrite(logger, words);
        }

        if (!full && (!EventLogDisk.IsConsequence(words) || _blindRestarts >= MostBlindRestarts))
        {
            // A disk that is broken: a restart does not repair it, and the server might not come back.
            return;
        }

        if (disk.HasMargin && disk.FreeBytes < Needed)
        {
            GiveBack();
        }

        if (disk.FreeBytes < Needed)
        {
            if (!_saidWaiting)
            {
                _saidWaiting = true;
                LogWaits(logger, Needed / Megabyte, disk.FreeBytes / Megabyte);
            }

            return;
        }

        if (now < _next || !await disk.IsTurnAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        _blindRestarts += full ? 0 : 1;
        _next = now + _pause;
        LogRestarts(logger, disk.FreeBytes / Megabyte, _pause);
        _pause = _pause * 2 < _longestPause ? _pause * 2 : _longestPause;
        _switchedOff = false;
        await disk.RestartAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, time, stoppingToken).ConfigureAwait(false);
                await LookAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever it is (the server is being stopped, a disk that does not answer): looked at again. It must not end the host.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogLookFailed(logger, ex);
            }
        }
    }

    private void Writes(DateTimeOffset now)
    {
        if (_problem is { } before)
        {
            if (before.Full)
            {
                Interlocked.Exchange(ref _wroteAgain, now.UtcTicks);
            }

            _problem = null;
            _blindRestarts = 0;
            LogWrites(logger, now - before.Since);
        }

        // It held for as long as the last pause: the next time is a new one.
        if (_pause > _firstPause && now >= _next)
        {
            _pause = _firstPause;
        }

        try
        {
            Restore();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SayNoMargin(ex);
        }
    }

    /// <summary>Makes the margin when it is missing and there is room for more than it.</summary>
    private void Restore()
    {
        var margin = disk.MarginBytes;
        if (margin > 0 && !disk.HasMargin && disk.FreeBytes >= margin + Math.Min(SpareBytes, margin * 2))
        {
            disk.MakeMargin();
            _saidNoMargin = false;
            LogMargin(logger, margin / Megabyte);
        }
    }

    private void SayNoMargin(Exception why)
    {
        if (!_saidNoMargin)
        {
            _saidNoMargin = true;
            LogNoMargin(logger, why);
        }
    }

    private void GiveBack()
    {
        disk.GiveMarginBack();
        LogGivenBack(logger, disk.MarginBytes / Megabyte);
    }

    [LoggerMessage(EventId = 1175, Level = LogLevel.Information, Message = "{Megabytes} MB are kept free for the event log on a full disk")]
    private static partial void LogMargin(ILogger logger, long megabytes);

    [LoggerMessage(EventId = 1176, Level = LogLevel.Warning, Message = "No disk space can be kept free for the event log on a full disk")]
    private static partial void LogNoMargin(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1177, Level = LogLevel.Critical, Message = "The event log does not write: {Words}")]
    private static partial void LogDoesNotWrite(ILogger logger, string words);

    [LoggerMessage(EventId = 1178, Level = LogLevel.Warning, Message = "The {Megabytes} MB kept free for the event log are given back: free disk space now, there is no second margin")]
    private static partial void LogGivenBack(ILogger logger, long megabytes);

    [LoggerMessage(EventId = 1179, Level = LogLevel.Error, Message = "The event log server is restarted as soon as {Needed} MB are free; now {Free} MB are")]
    private static partial void LogWaits(ILogger logger, long needed, long free);

    [LoggerMessage(EventId = 1180, Level = LogLevel.Warning, Message = "The event log server is restarted so that it writes again ({Free} MB are free); if that does not help, not again for {Pause}")]
    private static partial void LogRestarts(ILogger logger, long free, TimeSpan pause);

    [LoggerMessage(EventId = 1181, Level = LogLevel.Information, Message = "The event log writes again after {Duration}")]
    private static partial void LogWrites(ILogger logger, TimeSpan duration);

    [LoggerMessage(EventId = 1182, Level = LogLevel.Warning, Message = "The disk of the event log could not be looked at")]
    private static partial void LogLookFailed(ILogger logger, Exception exception);
}
