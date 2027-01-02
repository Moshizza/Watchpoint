using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Central;

/// <summary>
/// What a central does on a session (spec FED §5): it stores one batch after the other and says so. The next message is read only then, so a child that sends faster than this site stores waits
/// in its own network buffers.
/// </summary>
internal sealed class CentralLink(LinkSession session, ReceivedStore store, TimeProvider time, ILogger logger) : ILinkWork
{
    /// <summary>So many items of one link are taken in a second: more than any filter lets through, and no more than this site can bear of a child that keeps to none.</summary>
    public const int MaxItemsPerSecond = 20_000;

    private static readonly TimeSpan _again = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private Progress _progress = Progress.Of(session.Number);
    private (long Since, int Items) _pace = (time.GetTimestamp(), 0);

    public Task RunAsync(CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, time, ct);

    public async Task ReceiveAsync(Envelope message, CancellationToken ct)
    {
        // Without a place it is none. A way that this release does not know gets no answer: what it asks for is not done.
        if (message.Batch is not { Upto: { Log: "log" or "sys" or Child.PictureFeed.Way } upto } batch)
        {
            return;
        }

        await PaceAsync(batch.Items.Count, ct).ConfigureAwait(false);
        while (true)
        {
            try
            {
                if (await store.StoreAsync(session, _progress, batch, ct).ConfigureAwait(false) is not { } next)
                {
                    session.End(Contracts.FedErrors.LinkReplacedCode);
                    return;
                }

                _progress = next;
                session.Post(new Envelope { Stored = upto });
                return;
            }
#pragma warning disable CA1031 // Whatever the database says: nothing was stored, and the same batch is tried again. The link stands, and the child waits.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                FederationLog.BatchNotStored(logger, ex, session.Entry.Link.Id.Value);
                await Task.Delay(_again, time, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task PaceAsync(int items, CancellationToken ct)
    {
        var passed = time.GetElapsedTime(_pace.Since);
        if (passed >= _second)
        {
            _pace = (time.GetTimestamp(), 0);
        }
        else if (_pace.Items >= MaxItemsPerSecond)
        {
            await Task.Delay(_second - passed, time, ct).ConfigureAwait(false);
            _pace = (time.GetTimestamp(), 0);
        }

        _pace.Items += items;
    }
}
