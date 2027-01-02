using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// Tells the central what it must delete (spec FED §7): at the begin of each session all that is kept, whether it has confirmed it once or not, and then what comes. An erase is sent after everything
/// that was made without knowing of it, so nothing of the person arrives behind it.
/// </summary>
internal sealed class ErasureFeed(LinkSession session, ErasureStore erasures, LinkAudit audit, Func<string, Guid, DateTimeOffset, ErasureDocument, Item> make, IReadOnlyList<Feed> others, Func<Outgoing?> current, TimeProvider time, ILogger logger)
    : Feed(session, Way, current, time, logger)
{
    public const string Way = "erasures";

    private static readonly TimeSpan _look = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _sweep = TimeSpan.FromHours(1);

    private readonly string _incarnation = session.Number.ToString(CultureInfo.InvariantCulture);
    private readonly TaskCompletionSource _known = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<(ulong Place, Guid[] Erasures)> _sent = new();
    private long _place;
    private ulong _stored;

    /// <summary>Gets a task that ends when this node knows what was erased: nothing may be sent before.</summary>
    public Task Known => _known.Task;

    public override void SightChanged()
    {
        // What must be deleted does not depend on what is seen.
    }

    public override void Stored(Position position)
    {
        base.Stored(position);
        if (position.Log == Way && position.Incarnation == _incarnation)
        {
            Volatile.Write(ref _stored, position.Position_);
        }
    }

    protected override async Task SendAsync(CancellationToken ct)
    {
        var told = new HashSet<Guid>();
        var swept = Time.GetTimestamp();
        using var timer = new PeriodicTimer(_look, Time);
        do
        {
            await ConfirmAsync(ct).ConfigureAwait(false);
            if (Time.GetElapsedTime(swept) >= _sweep)
            {
                await erasures.SweepAsync(ct).ConfigureAwait(false);
                swept = Time.GetTimestamp();
            }
            else
            {
                await erasures.ReadAsync(ct).ConfigureAwait(false);
            }

            var fresh = erasures.For(Session.Entry.Link).Where(e => !told.Contains(e.Id)).ToArray();
            if (fresh.Length > 0)
            {
                if (_known.Task.IsCompleted)
                {
                    foreach (var other in others)
                    {
                        other.SightChanged();
                        await other.PassedAsync(ct).ConfigureAwait(false);
                    }
                }

                foreach (var some in fresh.Chunk(MaxIds))
                {
                    var batch = new Batch { Items = { some.Select(e => make(ItemKinds.Erase, e.Id, e.Before, new ErasureDocument(e.Person is null ? "personalData" : "person", e.Person, e.Before))) } };
                    var place = ++_place;
                    await Window(_incarnation).SendAsync(() => (batch, place), ct).ConfigureAwait(false);

                    // Only now: one that was given up before is not confirmed by what comes after it.
                    _sent.Enqueue(((ulong)place, [.. some.Select(e => e.Id)]));
                    told.UnionWith(some.Select(e => e.Id));
                }
            }

            _known.TrySetResult();
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task ConfirmAsync(CancellationToken ct)
    {
        while (_sent.TryPeek(out var first) && first.Place <= Volatile.Read(ref _stored))
        {
            if (await erasures.ConfirmedAsync(Session.Entry.Link.Id, first.Erasures, ct).ConfigureAwait(false) is > 0 and var count)
            {
                FederationLog.ErasuresConfirmed(Logger, count, Session.Entry.Link.Id.Value);
                await audit.WriteAsync("federation.erasuresConfirmed", Session.Entry.Link).ConfigureAwait(false);
            }

            _sent.TryDequeue(out _);
        }
    }
}
