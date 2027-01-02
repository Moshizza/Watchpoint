using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// Tells the central what it must delete (spec FED §9): at the begin of each session all that is kept, whether it has confirmed it once or not, and then what comes. An erase is sent after everything
/// that was made without knowing of it, so nothing of the person arrives behind it.
/// </summary>
internal sealed class ErasureFeed(LinkSession session, ErasureStore erasures, LinkAudit audit, Func<string, Guid, DateTimeOffset, ErasureDocument, Item> make, IReadOnlyList<Feed> others, TimeProvider time, ILogger logger)
    : Feed(session, Way, time, logger)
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
        var swept = time.GetTimestamp();
        using var timer = new PeriodicTimer(_look, time);
        do
        {
            await ConfirmAsync(ct).ConfigureAwait(false);
            if (time.GetElapsedTime(swept) >= _sweep)
            {
                await erasures.SweepAsync(ct).ConfigureAwait(false);
                swept = time.GetTimestamp();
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
                    await Task.WhenAll(others.Select(o => o.RestartAsync(ct))).ConfigureAwait(false);
                }

                _place++;
                _sent.Enqueue(((ulong)_place, [.. fresh.Select(e => e.Id)]));
                await Window(_incarnation).SendAsync(fresh.Select(e => (make(ItemKinds.Erase, e.Id, e.Before, new ErasureDocument(e.Person is null ? "personalData" : "person", e.Person, e.Before)), _place)), _place, ct)
                    .ConfigureAwait(false);
                told.UnionWith(fresh.Select(e => e.Id));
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
