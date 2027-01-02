using Watchpoint.Integration.Modbus.Mapping;
using Watchpoint.Integration.Modbus.Protocol;

namespace Watchpoint.Integration.Modbus.Engine;

/// <summary>
/// What a unit said it does not have (C-MODBUS §7.2). A request for several addresses that is refused names none of them: the block is read in
/// smaller parts from then on, one cut a round, until the address is alone. Only its points are left out, for <see cref="RetryAfter"/>.
/// </summary>
/// <param name="time">The clock.</param>
internal sealed class IllegalAddresses(TimeProvider time)
{
    /// <summary>How long an address is left out before it is asked for again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();

    /// <summary>Where a block has to begin. Kept: an address that is asked for again after its time does not take others with it.</summary>
    private readonly HashSet<(ModbusTable Table, int Address)> _cuts = [];

    /// <summary>Until when an address is left out.</summary>
    private readonly Dictionary<(ModbusTable Table, int Address), DateTimeOffset> _out = [];

    /// <summary>Gets whether an address is left out now.</summary>
    public bool AnyLeftOut
    {
        get
        {
            lock (_lock)
            {
                return _out.Values.Any(until => until > time.GetUtcNow());
            }
        }
    }

    /// <summary>Whether an answer says that the request can never work, unlike busy (06) or a gateway without an answer (0A, 0B).</summary>
    /// <param name="code">The exception code.</param>
    /// <returns>Whether it is about the request.</returns>
    public static bool IsAboutTheRequest(byte code) =>
        code is ModbusExceptionCodes.IllegalFunction or ModbusExceptionCodes.IllegalAddress or ModbusExceptionCodes.IllegalValue;

    /// <summary>The blocks to read now.</summary>
    /// <param name="planned">The blocks as planned.</param>
    /// <param name="maxGap">The largest gap within a block.</param>
    /// <param name="maxRegisters">The most registers of a block.</param>
    /// <returns><paramref name="planned"/> itself as long as the unit refused nothing.</returns>
    public IReadOnlyList<ReadBlock> Without(IReadOnlyList<ReadBlock> planned, int maxGap, int maxRegisters)
    {
        lock (_lock)
        {
            if (_cuts.Count == 0 && _out.Count == 0)
            {
                return planned;
            }

            var now = time.GetUtcNow();
            return ReadPlanner.PlanReads(planned.SelectMany(b => b.Points).Where(p => !(_out.TryGetValue((p.Table, p.Address), out var until) && until > now)),
                maxGap, maxRegisters, cuts: _cuts);
        }
    }

    /// <summary>A block was refused.</summary>
    /// <param name="block">The block.</param>
    /// <param name="code">The exception code.</param>
    /// <returns>The points that are left out from now on: empty while the block can be made smaller.</returns>
    public IReadOnlyList<PointDefinition> Refused(ReadBlock block, byte code)
    {
        lock (_lock)
        {
            // Without the function there is nothing to look for: every address of the table would be refused.
            if (code != ModbusExceptionCodes.IllegalFunction && Cut(block))
            {
                return [];
            }

            foreach (var point in block.Points)
            {
                _cuts.Add((point.Table, point.Address));
                _cuts.Add((point.Table, point.Address + point.Length));
                _out[(point.Table, point.Address)] = time.GetUtcNow() + RetryAfter;
            }

            return block.Points;
        }
    }

    /// <summary>First nothing is read any more that no point asked for, then the block is halved.</summary>
    private bool Cut(ReadBlock block)
    {
        var starts = new List<int>();
        var gaps = new List<int>();
        var end = (int)block.StartingAddress;
        foreach (var point in block.Points)
        {
            // A point that begins within the one before it cannot be read apart.
            if (point.Address >= end && point.Address > block.StartingAddress)
            {
                starts.Add(point.Address);
                if (point.Address > end)
                {
                    gaps.Add(point.Address);
                }
            }

            end = Math.Max(end, point.Address + point.Length);
        }

        if (starts.Count == 0)
        {
            return false;
        }

        foreach (var cut in gaps.Count > 0 ? gaps : [starts[starts.Count / 2]])
        {
            _cuts.Add((block.Table, cut));
        }

        return true;
    }
}
