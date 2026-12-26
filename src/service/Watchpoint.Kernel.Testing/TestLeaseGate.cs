using Watchpoint.Kernel.Time;

namespace Watchpoint.Kernel.Testing;

/// <summary>Leases that the test gives and takes, each by its name; none is held at first.</summary>
public sealed class TestLeaseGate : ILeaseGate
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.Ordinal);

    /// <summary>Gives a lease.</summary>
    /// <param name="lease">The name.</param>
    public void Gain(string lease)
    {
        lock (_gate)
        {
            Of(lease).Held.TrySetResult(Of(lease).Lost.Token);
        }
    }

    /// <summary>Takes a lease: the token of who holds it is cancelled.</summary>
    /// <param name="lease">The name.</param>
    public void Lose(string lease)
    {
        Lease lost;
        lock (_gate)
        {
            lost = Of(lease);
            _leases[lease] = new Lease();
        }

        lost.Lost.Cancel();
    }

    /// <inheritdoc />
    public async ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct)
    {
        Task<CancellationToken> held;
        lock (_gate)
        {
            held = Of(lease).Held.Task;
        }

        return await held.WaitAsync(ct).ConfigureAwait(false);
    }

    private Lease Of(string name) => _leases.TryGetValue(name, out var lease) ? lease : _leases[name] = new Lease();

    private sealed class Lease
    {
        public TaskCompletionSource<CancellationToken> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Lost { get; } = new();
    }
}
