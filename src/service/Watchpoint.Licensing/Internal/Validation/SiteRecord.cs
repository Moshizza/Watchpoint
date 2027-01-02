using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>An open finding (spec LIC §10).</summary>
/// <param name="Kind">A <see cref="LicenceIssueKind"/>; text, so that a kind of a newer version survives.</param>
/// <param name="Node">The node it is about, empty for the site.</param>
/// <param name="Since">Since when it is open.</param>
/// <param name="GraceUntil">Until when its time of grace lasts; none for a kind without one.</param>
/// <param name="EndedAt">When its time was first seen to have ended; from then on it restricts.</param>
/// <param name="Extended">Whether it came back and got its one more day.</param>
/// <param name="Quota">The quota an overuse is about; none in a finding of an older version, which did not say.</param>
internal sealed record KeptFinding(string Kind, string Node, DateTimeOffset Since, DateTimeOffset? GraceUntil, DateTimeOffset? EndedAt, bool Extended = false, string? Quota = null);

/// <summary>A finding that was closed, for when it comes back.</summary>
internal sealed record PastFinding(KeptFinding Finding, DateTimeOffset ClosedAt);

/// <summary>A licence by its id and version.</summary>
internal sealed record LicenceVersion(string Id, int Version);

/// <summary>That a licence was replaced.</summary>
/// <param name="By">The id of the licence that replaced it.</param>
/// <param name="IssuedAt">When that one was issued; what is issued later under the old id is not replaced.</param>
internal sealed record Replacement(string By, DateTimeOffset IssuedAt);

/// <summary>
/// What a site keeps about its licence (spec LIC §7.7). There are several copies of it, in the database and with each node; they are merged, so that none
/// of them has to be the newest. Everything here is a rule about one or two records, without input or output: <see cref="LicenceRecords"/> keeps them.
/// </summary>
internal sealed record SiteRecord
{
    /// <summary>How long a finding has at least when its old start comes back with a backup.</summary>
    public static readonly TimeSpan AfterRestore = TimeSpan.FromDays(14);

    /// <summary>How far the system clock may be behind the issue date of a licence that starts the time again: it is right, and a little late.</summary>
    public static readonly TimeSpan LittleBehind = TimeSpan.FromDays(1);

    private const int MaxReturns = 3;

    /// <summary>The installation it belongs to.</summary>
    public Guid Site { get; init; }

    /// <summary>How often it was written: of two copies the one with more is newer.</summary>
    public long Count { get; init; }

    /// <summary>How often the time was started again; the time of an earlier count is worth nothing.</summary>
    public int Resets { get; init; }

    /// <summary>The time of the licence.</summary>
    public DateTimeOffset Time { get; init; }

    public DateTimeOffset? TrialStart { get; init; }

    /// <summary>How far the time of the licence went forward since the start of the trial while the site did not run: that was no use of it.</summary>
    public TimeSpan TrialPaused { get; init; }

    /// <summary>Gets when the trial ends: after 30 days of use.</summary>
    [JsonIgnore]
    public DateTimeOffset? TrialEnd => TrialStart + TrialPaused + TrialService.Length;

    /// <summary>When an online-validated licence was last proven: its first import, or an accepted check-in.</summary>
    public DateTimeOffset? Validated { get; init; }

    /// <summary>Every licence that was accepted, with its highest version.</summary>
    public Dictionary<string, int> Licences { get; init; } = [];

    /// <summary>The licences that an accepted one replaces, by their id.</summary>
    public Dictionary<string, Replacement> Replaced { get; init; } = [];

    /// <summary>The latest issue date among them.</summary>
    public DateTimeOffset? LastIssued { get; init; }

    /// <summary>The licence that was imported last.</summary>
    public LicenceVersion? Current { get; init; }

    /// <summary>The row of it, which tells an import that was interrupted from a database of an earlier day.</summary>
    public Guid? CurrentRow { get; init; }

    public List<KeptFinding> Findings { get; init; } = [];

    /// <summary>The findings that were closed in the last days.</summary>
    public List<PastFinding> Past { get; init; } = [];

    /// <summary>When each node last wrote, in the time of the licence.</summary>
    public Dictionary<string, DateTimeOffset> Nodes { get; init; } = [];

    /// <summary>The run (one start of the service) in which each node last wrote.</summary>
    public Dictionary<string, Guid> Runs { get; init; } = [];

    /// <summary>How often a backup gave findings more time.</summary>
    public int Returns { get; init; }

    /// <summary>What a newer version keeps and this one does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? More { get; set; }

    /// <summary>One record of two copies: the newer one, and what only makes things later, earlier or more.</summary>
    public static SiteRecord Merge(SiteRecord a, SiteRecord b)
    {
        var (newer, older) = a.Count >= b.Count ? (a, b) : (b, a);
        var licences = new Dictionary<string, int>(newer.Licences, StringComparer.Ordinal);
        foreach (var (id, version) in older.Licences)
        {
            licences[id] = Math.Max(version, licences.GetValueOrDefault(id, version));
        }

        return newer with
        {
            Resets = Math.Max(a.Resets, b.Resets),
            Time = a.Resets == b.Resets ? Latest(a.Time, b.Time)!.Value : a.Resets > b.Resets ? a.Time : b.Time,
            TrialStart = a.TrialStart is { } x && b.TrialStart is { } y ? (x < y ? x : y) : a.TrialStart ?? b.TrialStart,
            TrialPaused = a.TrialPaused > b.TrialPaused ? a.TrialPaused : b.TrialPaused,
            Licences = licences,
            Replaced = Later(older.Replaced, newer.Replaced),
            LastIssued = Latest(a.LastIssued, b.LastIssued),
            Returns = Math.Max(a.Returns, b.Returns),
        };
    }

    /// <summary>The time goes on. What a node cannot measure, because it did not run, is added to the times of grace.</summary>
    /// <param name="node">The node that writes.</param>
    /// <param name="now">The time of the licence.</param>
    /// <param name="off">How far its time went forward while it did not run.</param>
    public SiteRecord Pass(string node, DateTimeOffset now, TimeSpan off)
    {
        // The site did not run only when no other node went on with its time meanwhile.
        TimeSpan Since(DateTimeOffset last) => now - last is var gone && (gone < off ? gone : off) is var pause && pause > LicenceClock.Usual ? pause : TimeSpan.Zero;
        var (own, site) = (Since(Nodes.TryGetValue(node, out var wrote) ? wrote : Time), Since(Time));
        return this with
        {
            Time = now,
            TrialPaused = TrialStart is null ? TimeSpan.Zero : TrialPaused + site,
            Nodes = new Dictionary<string, DateTimeOffset>(Nodes, StringComparer.Ordinal) { [node] = now },
            Findings = [.. Findings.Select(f => f.EndedAt is null && f.GraceUntil is { } until && (f.Node.Length == 0 ? site : f.Node == node ? own : TimeSpan.Zero) is var pause
                ? f with { GraceUntil = until + pause } : f)],
        };
    }

    /// <summary>The time starts again from <paramref name="now"/>, an earlier one; a time of grace has as much left as before.</summary>
    public SiteRecord StartAgain(DateTimeOffset now) => Time <= now ? this : this with
    {
        Resets = Resets + 1,
        Time = now,
        Validated = Validated > now ? now : Validated,
        Nodes = Nodes.ToDictionary(n => n.Key, n => n.Value > now ? now : n.Value, StringComparer.Ordinal),
        Past = [.. Past.Select(p => new PastFinding(p.Finding with { GraceUntil = p.Finding.GraceUntil - (Time - now) }, p.ClosedAt - (Time - now)))],
        Findings = [.. Findings.Select(f => f.EndedAt is null && f.GraceUntil > Time ? f with { GraceUntil = f.GraceUntil - (Time - now) } : f)],
    };

    /// <summary>
    /// A licence is imported. One that was here before changes nothing but which one is the current. A newly issued one (after every one accepted so far) closes what restricts the
    /// site, and puts right a time that is ahead of the system clock. No time of the site is held against a date of the licence: either clock can be wrong.
    /// </summary>
    /// <param name="licence">The licence.</param>
    /// <param name="system">What the system clock says.</param>
    /// <param name="row">Its row in the database.</param>
    public SiteRecord Accept(LicencePayload licence, DateTimeOffset system, Guid? row = null)
    {
        var current = new LicenceVersion(licence.LicenceId, licence.Version);
        if (Knows(licence))
        {
            return this with { Current = current, CurrentRow = row, Replaced = Later(Replaced, ReplacedBy(licence)) };
        }

        var newly = IsNew(licence);
        var record = newly && StartsAgainAt(licence, system) is { } again ? StartAgain(again) : this;
        return record with
        {
            Licences = new Dictionary<string, int>(Licences, StringComparer.Ordinal) { [licence.LicenceId] = licence.Version },
            Replaced = Later(Replaced, ReplacedBy(licence)),
            LastIssued = Latest(LastIssued, licence.IssuedAt),
            Validated = newly ? record.Time : Latest(Validated, licence.IssuedAt),
            Current = current,
            CurrentRow = row,
            Past = newly ? [] : record.Past,
            Findings = newly ? [.. record.Findings.Where(f => !Closes(f))] : record.Findings,
        };

        // What was found at a time that is still to come was found while the clock was ahead.
        bool Closes(KeptFinding f) => f.EndedAt is not null || OnlyByLicence(f.Kind) || f.Since > record.Time;
    }

    /// <summary>From when a newly issued licence starts the time again: the system clock, or its issue date when that clock is at most a day behind it.</summary>
    /// <returns>The time, or <see langword="null"/> when the system clock is too far behind to be believed.</returns>
    public static DateTimeOffset? StartsAgainAt(LicencePayload licence, DateTimeOffset system) =>
        licence.IssuedAt <= system ? system : licence.IssuedAt - system <= LittleBehind ? licence.IssuedAt : null;

    /// <summary>
    /// Whether the licence of the database is one whose import was interrupted before this record knew of it: an accepted one in its highest version, imported after the current one.
    /// The row of the current one must still be there, which a database of an earlier day does not have.
    /// </summary>
    /// <param name="licence">The licence of the database.</param>
    /// <param name="row">Its row.</param>
    public bool WasInterrupted(LicencePayload licence, Guid row) => Current is { } current && CurrentRow is { } before && (current.Id != licence.LicenceId || current.Version != licence.Version)
        && Licences.GetValueOrDefault(licence.LicenceId) == licence.Version && row.CompareTo(before) > 0;

    /// <summary>What a licence replaces; never itself.</summary>
    public static Dictionary<string, Replacement> ReplacedBy(LicencePayload licence) => (licence.Replaces ?? []).Where(id => id != licence.LicenceId).Distinct(StringComparer.Ordinal)
        .ToDictionary(id => id, _ => new Replacement(licence.LicenceId, licence.IssuedAt), StringComparer.Ordinal);

    /// <summary>Of two lists all, and of one licence the replacement that was issued later.</summary>
    public static Dictionary<string, Replacement> Later(IReadOnlyDictionary<string, Replacement> a, IReadOnlyDictionary<string, Replacement> b) => a.Concat(b)
        .GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(r => r.Value).MaxBy(r => r.IssuedAt)!, StringComparer.Ordinal);

    /// <summary>Whether a licence was issued after every one accepted so far.</summary>
    public bool IsNew(LicencePayload licence) => !Knows(licence) && !(LastIssued >= licence.IssuedAt);

    /// <summary>Whether this version of a licence, or a later one, was accepted before.</summary>
    public bool Knows(LicencePayload licence) => Licences.TryGetValue(licence.LicenceId, out var version) && version >= licence.Version;

    /// <summary>Whether only a newly issued licence closes a finding of this kind: what was found has been written over since.</summary>
    public static bool OnlyByLicence(string kind) => kind is nameof(LicenceIssueKind.Tampered) or nameof(LicenceIssueKind.RecordsLost);

    /// <summary>Opens a finding that this record itself is the reason for.</summary>
    public SiteRecord Raise(LicenceIssueKind kind, TimeSpan grace) => Findings.Any(f => f.Kind == kind.ToString())
        ? this
        : this with { Findings = [.. Findings, new KeptFinding(kind.ToString(), "", Time, Time + grace, null)] };

    /// <summary>The record came back with a backup: an old start restricts nobody at once, unless that was done too often.</summary>
    public SiteRecord ComeBack() => Returns >= MaxReturns || Findings.All(f => !Short(f)) ? this : this with
    {
        Returns = Returns + 1,
        Findings = [.. Findings.Select(f => Short(f) ? f with { GraceUntil = Time + AfterRestore, EndedAt = null } : f)],
    };

    private bool Short(KeptFinding f) => f.EndedAt is not null || f.GraceUntil < Time + AfterRestore;

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;
}

/// <summary>The time in which the licence could not be evaluated (spec LIC §7): what was used of the two weeks, less what evaluations gave back.</summary>
/// <param name="Since">Since when the last time lasts, or lasted.</param>
/// <param name="For">How long the node has run without an evaluation.</param>
/// <param name="Before">How much of it is from before <paramref name="Since"/>.</param>
/// <param name="Over">Whether there is an evaluation again.</param>
internal sealed record UnknownState(DateTimeOffset Since, TimeSpan For, TimeSpan Before = default, bool Over = false)
{
    /// <summary>Without an evaluation, after the node has run for <paramref name="ran"/> since it last looked.</summary>
    public static UnknownState Failed(UnknownState? last, DateTimeOffset now, TimeSpan ran) => last switch
    {
        null => new UnknownState(now, TimeSpan.Zero),
        { Over: true } => new UnknownState(now, last.For, last.For),
        _ => last with { For = last.For + ran },
    };

    /// <summary>With one: each day gives back one, and never are more than two weeks to be given back.</summary>
    public static UnknownState? Evaluated(UnknownState? last, TimeSpan ran)
    {
        var most = Validation.Findings.Grace[LicenceIssueKind.StateUnknown];
        return last switch
        {
            null => null,
            { Over: false } => last with { For = last.For < most ? last.For : most, Over = true },
            _ => last.For > ran ? last with { For = last.For - ran } : null,
        };
    }
}

/// <summary>What a node keeps in its file, and in its bootstrap secrets.</summary>
/// <param name="Node">Whose it is.</param>
/// <param name="Site">Its copy of the record; none on a node that has never reached the database.</param>
/// <param name="Clock">Its clock.</param>
/// <param name="Status">Its last evaluation.</param>
/// <param name="Off">How long it was off, as far as the record does not have it yet.</param>
/// <param name="Unknown">Since when it cannot evaluate the licence.</param>
internal sealed record NodeRecord(string Node, SiteRecord? Site, ClockMemory Clock, StoredStatus? Status, TimeSpan Off = default, UnknownState? Unknown = null);
