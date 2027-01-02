using System.Collections.Concurrent;
using System.Security;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>What a node reads of its hardware (spec LIC §5.1).</summary>
/// <param name="Footprint">The five parts; an absent one has no value.</param>
/// <param name="Disks">Every disk that holds the system, in a fixed order; the first is the one of <paramref name="Footprint"/>.</param>
/// <param name="Absent">Why each absent part is absent.</param>
internal sealed record FootprintReading(Footprint Footprint, IReadOnlyList<string> Disks, IReadOnlyDictionary<FootprintComponentKind, PartAbsence> Absent)
{
    /// <summary>A footprint with nothing behind it.</summary>
    public static FootprintReading Of(Footprint footprint) => new(footprint,
        footprint.Get(FootprintComponentKind.Disk) is { } disk ? [disk] : [],
        FootprintComponent.All.Where(k => footprint.Get(k) is null).ToDictionary(k => k, _ => PartAbsence.Missing));

    public string? Get(FootprintComponentKind kind) => Footprint.Get(kind);

    /// <summary>The footprint to hold against a known one: with the disk that one names, when the system is on it too.</summary>
    public Footprint For(Footprint known) =>
        known.Get(FootprintComponentKind.Disk) is { } disk && Disks.Contains(disk)
            ? Footprint with { Components = new Dictionary<string, string?>(Footprint.Components) { [FootprintComponentKind.Disk.WireName()] = disk } }
            : Footprint;

    /// <summary>Whether it is no match only because parts of the licensed footprint could not be read.</summary>
    public bool IsUnreadable(Footprint licensed)
    {
        var match = FootprintMatcher.Match(licensed, For(licensed));
        return !match.IsMatch && match.MatchedCount + Absent.Count(a => a.Value is PartAbsence.NotAllowed or PartAbsence.Unreadable && licensed.Get(a.Key) is not null)
            >= FootprintMatcher.RequiredMatches;
    }
}

/// <summary>
/// Reads the parts one by one: one that fails is absent with its reason and stops nothing. As long as the process runs, a part that could not be read keeps
/// the value it had before; one that can be read counts as it is now.
/// </summary>
internal sealed class PartReader
{
    private readonly ConcurrentDictionary<FootprintComponentKind, IReadOnlyList<string>> _known = new();

    /// <summary>Reads the parts; a source throws when there is something that it cannot read.</summary>
    public FootprintReading Read(IReadOnlyDictionary<FootprintComponentKind, Func<IEnumerable<string?>>> sources)
    {
        var (values, absent) = (new Dictionary<FootprintComponentKind, string?>(), new Dictionary<FootprintComponentKind, PartAbsence>());
        IReadOnlyList<string> disks = [];
        foreach (var (kind, source) in sources)
        {
            var (hashes, reason) = Read(kind, source);
            values[kind] = hashes.Count > 0 ? hashes[0] : null;
            if (hashes.Count == 0)
            {
                absent[kind] = reason;
            }

            disks = kind == FootprintComponentKind.Disk ? hashes : disks;
        }

        return new FootprintReading(Footprint.Create(values), disks, absent);
    }

    /// <summary>The first source that has a value. One that fails is passed over, and its failure counts only when no other has one.</summary>
    public static string? First(params ReadOnlySpan<Func<string?>> sources)
    {
        Exception? failure = null;
        foreach (var source in sources)
        {
            try
            {
                if (source() is { } value)
                {
                    return value;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }
        }

        return failure is null ? null : throw failure;
    }

    private (IReadOnlyList<string> Hashes, PartAbsence Reason) Read(FootprintComponentKind kind, Func<IEnumerable<string?>> source)
    {
        PartAbsence reason;
        try
        {
            var raw = source().OfType<string>().ToList();
            IReadOnlyList<string> hashes = [.. raw.Select(r => FootprintComponent.NormalizeAndHash(kind, r)).OfType<string>().Distinct().Order(StringComparer.Ordinal)];
            _known[kind] = hashes;
            return (hashes, raw.Count == 0 ? PartAbsence.Missing : PartAbsence.Placeholder);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            reason = PartAbsence.NotAllowed;
        }
#pragma warning disable CA1031 // Whatever a source of the system throws, the other parts and the evaluation go on.
        catch (Exception)
#pragma warning restore CA1031
        {
            reason = PartAbsence.Unreadable;
        }

        return (_known.GetValueOrDefault(kind, []), reason);
    }
}
