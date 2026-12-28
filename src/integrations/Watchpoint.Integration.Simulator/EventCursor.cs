using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Resilience;

namespace Watchpoint.Integration.Simulator;

/// <summary>
/// The catch-up cursor (C-SIM §6.6): the highest event <c>seq</c> applied (store key <see cref="Key"/>), and apart from it the
/// earlier events the sink still held when it moved (<see cref="HeldKey"/>). An event of a device that is not imported yet
/// neither stops the cursor nor is lost by a crash or a stop: the next instance asks for it again, and only for it.
/// </summary>
#pragma warning disable CA1001 // The gate has no wait handle to free, and a held event may settle after the connector is disposed.
internal sealed class EventCursor(IConnectorContext context, ILogger logger)
#pragma warning restore CA1001
{
    /// <summary>The highest event <c>seq</c> applied.</summary>
    public const string Key = "cursor";

    /// <summary>The events at or below the cursor that are not durable yet (absent: none).</summary>
    public const string HeldKey = "cursor.held";

    /// <summary>The most held events remembered (32 KB of the store's 64 KB per value); beyond, the cursor passes them.</summary>
    public const int MaxHeld = 4096;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UnfinishedReports _unfinished = new();

    // Lost by an earlier instance: still to be reported.
    private readonly SortedSet<ulong> _missed = [];

    // Reported by this instance and held by its sink.
    private readonly SortedSet<ulong> _waiting = [];
    private ulong _cursor;
    private bool _loaded;
    private int _savedHeld;

    /// <summary>Gets the <c>seq</c> after which events are to be asked for.</summary>
    public ulong CatchUpAfter => _missed.Count > 0 ? Math.Min(_missed.Min - 1, _cursor) : _cursor;

    /// <summary>Reads the cursor, once: afterwards this instance knows better what its sink has.</summary>
    public async ValueTask LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            _cursor = await context.Store.GetAsync(Key, ct).ConfigureAwait(false) is { Length: sizeof(ulong) } cursor ? BitConverter.ToUInt64(cursor) : 0;
            var held = await context.Store.GetAsync(HeldKey, ct).ConfigureAwait(false) ?? [];
            for (var i = 0; i + sizeof(ulong) <= held.Length; i += sizeof(ulong))
            {
                if (BitConverter.ToUInt64(held, i) is > 0 and var seq && seq <= _cursor)
                {
                    _missed.Add(seq);
                }
            }

            _savedHeld = held.Length;
            _loaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the held events: the event log they were numbered in is gone.</summary>
    public void ForgetMissed() => _missed.Clear();

    /// <summary>Whether an event was not reported yet.</summary>
    public bool IsNew(ulong seq) => seq > _cursor || _missed.Contains(seq);

    /// <summary>Moves the cursor past events just reported, once they are durable; those the sink holds are remembered until they are.</summary>
    /// <param name="reported">The events, each with its device.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task AdvanceAsync(IReadOnlyCollection<(ulong Seq, DeviceKey Device)> reported, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await context.Sink.FlushAsync(ct).ConfigureAwait(false);
            foreach (var device in reported.GroupBy(r => r.Device, r => r.Seq))
            {
                var settled = context.Sink.FlushAsync([device.Key], CancellationToken.None).AsTask();
                if (settled.IsCompleted)
                {
                    await settled.ConfigureAwait(false);
                    _missed.ExceptWith(device);
                    continue;
                }

                List<ulong> seqs = [.. device];
                _missed.ExceptWith(seqs);
                _waiting.UnionWith(seqs);
                _unfinished.Add(SettleAsync(seqs, settled));
            }

            _cursor = Math.Max(_cursor, reported.Max(r => r.Seq));

            // The held events first: a crash between the two writes must not leave a cursor that hides them.
            await SaveHeldAsync(ct).ConfigureAwait(false);
            await context.Store.SetAsync(Key, BitConverter.GetBytes(_cursor), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The connector stops: what the sink settles in a moment is taken off the list, or the next instance asks for it again.</summary>
    public Task FinishAsync() => _unfinished.FinishAsync();

    private async Task SettleAsync(List<ulong> seqs, Task settled)
    {
        try
        {
            await settled.ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _waiting.ExceptWith(seqs);
                await SaveHeldAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
#pragma warning disable CA1031 // Stopped or not stored: the events stay in the store and the next instance asks for them.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SimLog.SimulatorHeldEventsKept(logger, ex, seqs.Count);
        }
    }

    private async Task SaveHeldAsync(CancellationToken ct)
    {
        var held = _missed.Concat(_waiting).Order().Take(MaxHeld).ToArray();
        if (held.Length == 0 && _savedHeld == 0)
        {
            return;
        }

        if (_missed.Count + _waiting.Count > MaxHeld)
        {
            SimLog.SimulatorHeldEventsUnprotected(logger, _missed.Count + _waiting.Count - MaxHeld);
        }

        await context.Store.SetAsync(HeldKey, held.SelectMany(BitConverter.GetBytes).ToArray(), ct).ConfigureAwait(false);
        _savedHeld = held.Length;
    }
}
