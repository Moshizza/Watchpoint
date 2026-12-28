using System.Globalization;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>Stream names and subjects of the event log (spec PIP §5.1), with the configured prefixes.</summary>
internal sealed class LogNaming(string subjectPrefix, string streamPrefix)
{
    private const string Mark = "._end";

    public LogNaming(PipelineOptions options)
        : this(options.SubjectPrefix, options.StreamPrefix)
    {
    }

    /// <summary>The stream name, e.g. <c>WP_LOG</c>.</summary>
    public string StreamName(LogStream stream) => streamPrefix + stream switch
    {
        LogStream.Log => "WP_LOG",
        LogStream.Cfg => "WP_CFG",
        LogStream.Sys => "WP_SYS",
        LogStream.Aut => "WP_AUT",
        _ => throw new ArgumentOutOfRangeException(nameof(stream), stream, "Unknown stream."),
    };

    /// <summary>The empty stream a node holds while it makes the missing streams, so that no other one does (<see cref="Nats.StreamProvisioner"/>).</summary>
    public string SetupStream => streamPrefix + "WP_SETUP";

    /// <summary>Tells whose <see cref="SetupStream"/> it is; nothing is published there.</summary>
    public string SetupSubject(Guid holder) => string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}.setup.{holder:N}");

    /// <summary>The empty stream that finds out how much room there is for all missing streams together.</summary>
    public string RoomStream => streamPrefix + "WP_ROOM";

    /// <summary>The subject of <see cref="RoomStream"/>; nothing is published there.</summary>
    public string RoomSubject => subjectPrefix + ".room";

    /// <summary>The subject filter that captures everything of a stream, e.g. <c>wp.log.&gt;</c>.</summary>
    public string StreamSubjects(LogStream stream) => Root(stream) + ".>";

    /// <summary>The subject of a record: <c>wp.log.&lt;pp&gt;.&lt;kind&gt;</c>, or <c>wp.cfg.&lt;kind&gt;</c> / <c>wp.sys.&lt;kind&gt;</c>.</summary>
    public string Subject(LogStream stream, int partition, string kind) => stream == LogStream.Log
        ? string.Create(CultureInfo.InvariantCulture, $"{Root(stream)}.{CheckPartition(partition):00}.{kind}")
        : Root(stream) + "." + kind;

    /// <summary>
    /// The subject of the marks that prove the end of a quiet stream (spec PIP §5.4): <c>wp.log._end</c>. No kind of a record begins with an
    /// underscore. Only a filter for everything of a stream matches it, so <see cref="IsMark"/> is asked wherever records are made of messages.
    /// </summary>
    public string MarkSubject(LogStream stream) => Root(stream) + Mark;

    /// <summary>The same by the name of the stream; <see langword="null"/> for a stream that is not of the log.</summary>
    public string? MarkSubject(string streamName) =>
        Enum.GetValues<LogStream>().Where(s => StreamName(s) == streamName).Select(MarkSubject).FirstOrDefault();

    /// <summary>Whether a message is a mark: it is no record, and nothing is missing where it stands.</summary>
    public static bool IsMark(string subject) => subject.EndsWith(Mark, StringComparison.Ordinal);

    /// <summary>The filter of one partition: <c>wp.log.&lt;pp&gt;.&gt;</c>.</summary>
    public string PartitionFilter(int partition) =>
        string.Create(CultureInfo.InvariantCulture, $"{Root(LogStream.Log)}.{CheckPartition(partition):00}.>");

    /// <summary>Where the owner of a partition listens for the observations of the other nodes: <c>wp.ingest.&lt;pp&gt;</c> (no stream holds it).</summary>
    public string IngestSubject(int partition) =>
        string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}.ingest.{CheckPartition(partition):00}");

    /// <summary>Where the owner of a partition listens for operations: <c>wp.ops.&lt;pp&gt;</c> (no stream holds it).</summary>
    public string OperationSubject(int partition) =>
        string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}.ops.{CheckPartition(partition):00}");

    /// <summary>Where the owner of a partition tells the other nodes something: <c>wp.nodes.&lt;topic&gt;.&lt;pp&gt;</c> (no stream holds it).</summary>
    public string BroadcastSubject(string topic, int partition) =>
        string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}.nodes.{topic}.{CheckPartition(partition):00}");

    /// <summary>Where the node asked about a key listens: <c>wp.calls.&lt;topic&gt;.&lt;key&gt;</c> (no stream holds it).</summary>
    public string CallSubject(string topic, Guid key) => $"{subjectPrefix}.calls.{topic}.{key:N}";

    /// <summary>The same for every partition: <c>wp.nodes.&lt;topic&gt;.*</c>.</summary>
    public string BroadcastSubjects(string topic) => $"{subjectPrefix}.nodes.{topic}.*";

    /// <summary>One filter per partition, or the whole log when all partitions are asked.</summary>
    public IReadOnlyList<string> PartitionFilters(IReadOnlySet<int> partitions)
    {
        if (partitions.Count == Partitioning.PartitionCount && partitions.All(Partitioning.IsValid))
        {
            return [StreamSubjects(LogStream.Log)];
        }

        return [.. partitions.Order().Select(PartitionFilter)];
    }

    /// <summary>The subject filters of a consumer for kinds or kind patterns (empty: everything).</summary>
    public IReadOnlyList<string> KindFilters(LogStream stream, IReadOnlyList<string> kindFilter)
    {
        if (kindFilter.Count == 0)
        {
            return [StreamSubjects(stream)];
        }

        var prefix = stream == LogStream.Log ? Root(stream) + ".*." : Root(stream) + ".";
        return [.. kindFilter.Distinct(StringComparer.Ordinal).Select(pattern => prefix + pattern)];
    }

    /// <summary>
    /// A kind pattern is a kind where a token may be <c>*</c> and the last token may be <c>&gt;</c>, e.g. <c>alarm.*</c>.
    /// </summary>
    public static bool IsValidKindPattern(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > LogEnvelope.MaxKindLength)
        {
            return false;
        }

        var tokens = pattern.Split('.');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var wildcard = token == "*" || (token == ">" && i == tokens.Length - 1);
            if (!wildcard && !LogEnvelope.IsValidKind(token))
            {
                return false;
            }
        }

        return tokens.Length <= 4;
    }

    /// <summary>Returns whether a subject matches a NATS subject filter (<c>*</c> one token, trailing <c>&gt;</c> the rest).</summary>
    public static bool Matches(string filter, string subject)
    {
        var f = filter.Split('.');
        var s = subject.Split('.');
        for (var i = 0; i < f.Length; i++)
        {
            if (f[i] == ">")
            {
                return s.Length > i;
            }

            if (i >= s.Length || (f[i] != "*" && !string.Equals(f[i], s[i], StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return f.Length == s.Length;
    }

    private static int CheckPartition(int partition) => Partitioning.IsValid(partition)
        ? partition
        : throw new ArgumentOutOfRangeException(nameof(partition), partition, "Partition must be 0 to 63.");

    private string Root(LogStream stream) => subjectPrefix + stream switch
    {
        LogStream.Log => ".log",
        LogStream.Cfg => ".cfg",
        LogStream.Sys => ".sys",
        LogStream.Aut => ".aut",
        _ => throw new ArgumentOutOfRangeException(nameof(stream), stream, "Unknown stream."),
    };
}
