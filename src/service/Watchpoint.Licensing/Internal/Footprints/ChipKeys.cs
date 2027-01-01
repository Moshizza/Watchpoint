using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>What a node knows of its chip.</summary>
/// <param name="State">Whether there is a key.</param>
/// <param name="Key">The name of the key (<see cref="Format.NodeFootprint.ChipKeyOf"/>), only with <see cref="ChipState.Present"/>.</param>
internal sealed record ChipReading(ChipState State, string? Key = null)
{
    public static ChipReading Missing { get; } = new(ChipState.Missing);
}

/// <summary>The security chip of this machine.</summary>
internal interface IChip
{
    /// <summary>Lets the chip sign a random value with its key for the licence, and names that key. Throws when the chip cannot be used.</summary>
    ChipReading Read();
}

/// <summary>The key in the chip of this node (spec LIC §5.4, ADR-005). Nothing that goes wrong with a chip stops the evaluation of the licence.</summary>
internal sealed class ChipKeys(IChip chip, IFootprintCollector collector, TimeProvider time, ILogger<ChipKeys> logger)
{
    /// <summary>How long a chip may take. A command takes milliseconds to seconds.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private Task<ChipReading>? _reading;

    /// <summary>Gets what the last reading was, or <see langword="null"/> before the first.</summary>
    public ChipReading? Last { get; private set; }

    /// <summary>Asks the chip for its key.</summary>
    public async Task<ChipReading> ReadAsync(CancellationToken ct) => Last = await AskAsync(ct).ConfigureAwait(false);

    private async Task<ChipReading> AskAsync(CancellationToken ct)
    {
        if (collector.Virtualisation() != VirtualisationKind.None)
        {
            return new ChipReading(ChipState.Virtual);
        }

        Task<ChipReading> reading;
        lock (_gate)
        {
            // One at a time: a chip that does not answer is not asked again and again.
            reading = _reading = _reading is { IsCompleted: false } ? _reading : Task.Run(chip.Read, CancellationToken.None);
        }

        try
        {
            return await reading.WaitAsync(Patience, time, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Last?.State != ChipState.Unusable)
            {
                LicensingLog.ChipUnusable(logger, ex);
            }

            return new ChipReading(ChipState.Unusable);
        }
    }
}
