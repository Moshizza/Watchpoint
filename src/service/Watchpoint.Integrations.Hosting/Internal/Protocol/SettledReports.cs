using System.Collections.Concurrent;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>
/// Tells the host what is settled of the reports the node held (IHO §5.3), in one message for each batch: a remote host deletes the
/// rows of a message in one transaction. The first states of 50,000 devices, each in a message of its own, took it seconds in
/// which it sent nothing (#884).
/// </summary>
/// <param name="send">Sends a message to the host.</param>
/// <param name="run">Runs the sending a moment later (<see cref="Collect"/>), on another thread.</param>
internal sealed class SettledReports(Action<ObservationSettled> send, Action<Action> run)
{
    /// <summary>How long is collected before a message is sent.</summary>
    public static readonly TimeSpan Collect = TimeSpan.FromMilliseconds(20);

    private readonly ConcurrentQueue<(ulong Batch, IReadOnlyList<uint> Items)> _settled = new();
    private int _sending;

    /// <summary>These items of a batch are settled; they are sent with what else is settled until the sender has its turn.</summary>
    public void Add(ulong batch, IReadOnlyList<uint> items)
    {
        _settled.Enqueue((batch, items));
        if (Interlocked.Exchange(ref _sending, 1) == 0)
        {
            run(SendAll);
        }
    }

    private void SendAll()
    {
        do
        {
            Dictionary<ulong, ObservationSettled> messages = [];
            while (_settled.TryDequeue(out var next))
            {
                if (!messages.TryGetValue(next.Batch, out var message))
                {
                    messages[next.Batch] = message = new ObservationSettled { Batch = next.Batch };
                }

                message.Items.Add(next.Items);
            }

            foreach (var message in messages.Values)
            {
                send(message);
            }

            Interlocked.Exchange(ref _sending, 0);
        }
        while (!_settled.IsEmpty && Interlocked.Exchange(ref _sending, 1) == 0);
    }
}
