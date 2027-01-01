using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;

namespace Watchpoint.Pipeline.Internal.Partitions;

/// <summary>Which observed values come in without their personal members (spec PIP §7.2, STA §6.7).</summary>
/// <param name="personal">What is personal; asked only for a value that is past, because it needs the type catalogue.</param>
/// <param name="directory">The types of the devices; asked only then too, because it needs the registry.</param>
/// <param name="limit">The limit of the site, if this node has one.</param>
internal sealed class PersonalValues(Func<PersonalData> personal, Func<IIngestDirectory> directory, IPersonalDataLimit? limit)
{
    /// <summary>Whether the personal data of a value may not come in: it is older than the limit, or not known to be newer than what was cleared.</summary>
    public bool IsPast(IngestItem item, DateTimeOffset? clearedUpTo, DateTimeOffset now) =>
        (clearedUpTo is { } upTo && (item.SourceTime is not { } source || source <= upTo))
        || (limit?.Limit is { } kept && (item.SourceTime ?? item.ReceivedTime) <= now - kept);

    /// <summary>A value of the property of an observation without its personal members.</summary>
    public WpValue Clear(IngestItem item, WpValue value) =>
        personal().Clear((item.Device is { } device ? directory().FindDevice(device) : directory().FindServer(item.Server!.Value))?.Type?.Ref, item.Property, value);
}
