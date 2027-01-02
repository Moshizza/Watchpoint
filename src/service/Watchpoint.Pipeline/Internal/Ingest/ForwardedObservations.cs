using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>A validated observation on its way to another node (spec PIP §8.1).</summary>
internal sealed record ForwardedObservation(
    Guid Id,
    ObservationKind Kind,
    Guid? Dev,
    Guid? Srv,
    string? Path,
    WpValue? Value,
    Quality Quality,
    IReadOnlyDictionary<string, WpValue>? Payload,
    Severity Severity,
    HealthRecordBody? Health,
    DateTimeOffset Ts,
    DateTimeOffset? Src,
    DateTimeOffset? Drifted,
    Guid? Command,
    bool Replayed,
    ScriptCause? Script = null);

/// <summary>Observations of one connection for one partition (spec PIP §8.1).</summary>
/// <param name="Lane">The sender's lane: one per process, connection and partition.</param>
/// <param name="Number">The number of the attempt in the lane; the same number again is the same attempt.</param>
/// <param name="Connection">The connection.</param>
/// <param name="Token">The lease token under which the sender ran the connection.</param>
/// <param name="After">Set when an earlier attempt may have been processed: its records can only be after this sequence of the log.</param>
/// <param name="Lease">The token of the lease of the partition for which it is sent: under another one it is late. An older version does not send it.</param>
/// <param name="Items">The observations, in order.</param>
internal sealed record ForwardedRequest(Guid Lane, long Number, Guid Connection, ulong? Token, long? After, ulong? Lease, IReadOnlyList<ForwardedObservation> Items);

/// <summary>An observation refused for good.</summary>
internal sealed record ForwardedError(int Index, ErrorKind Kind, string Code, string? Detail);

/// <summary>The answer of the owner.</summary>
/// <param name="Here">Whether this node took the request; otherwise it reached no worker.</param>
/// <param name="Sequence">The last sequence of the log known to the owner.</param>
/// <param name="Outcomes">One outcome per observation.</param>
/// <param name="Errors">The errors of the rejected ones.</param>
internal sealed record ForwardedAnswer(bool Here, long Sequence, IReadOnlyList<DeliveryOutcome> Outcomes, IReadOnlyList<ForwardedError> Errors);

/// <summary>The messages between nodes, with the JSON profile of the log.</summary>
internal static class ForwardedObservations
{
    private static readonly JsonSerializerOptions _json = WatchpointJson.Create(JsonProfile.Log, PipelineJsonContext.Default);
    private static readonly JsonTypeInfo<ForwardedObservation> _observation = (JsonTypeInfo<ForwardedObservation>)_json.GetTypeInfo(typeof(ForwardedObservation));
    private static readonly JsonTypeInfo<ForwardedRequest> _request = (JsonTypeInfo<ForwardedRequest>)_json.GetTypeInfo(typeof(ForwardedRequest));
    private static readonly JsonTypeInfo<ForwardedAnswer> _answer = (JsonTypeInfo<ForwardedAnswer>)_json.GetTypeInfo(typeof(ForwardedAnswer));

    /// <summary>One observation; its size decides how many go into a request.</summary>
    public static byte[] Write(IngestItem item) => JsonSerializer.SerializeToUtf8Bytes(
        new ForwardedObservation(
            item.Id,
            item.Kind,
            item.Device?.Value,
            item.Server?.Value,
            item.Kind switch
            {
                ObservationKind.Property => item.Property.Value,
                ObservationKind.Event => item.Event.Value,
                _ => null,
            },
            item.Kind == ObservationKind.Property ? item.Value : null,
            item.Quality,
            item.Payload,
            item.Severity,
            item.Health,
            item.ReceivedTime,
            item.SourceTime,
            item.DriftedSourceTime,
            item.Command?.Value,
            item.Replayed,
            item.Script),
        _observation);

    /// <summary>A request around observations already written.</summary>
    public static byte[] WriteRequest(Guid lane, long number, ConnectionId connection, ulong? token, long? after, ulong? lease, IEnumerable<byte[]> items)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("lane"u8, lane);
            writer.WriteNumber("number"u8, number);
            writer.WriteString("connection"u8, connection.Value);
            if (token is { } value)
            {
                writer.WriteNumber("token"u8, value);
            }

            if (after is { } sequence)
            {
                writer.WriteNumber("after"u8, sequence);
            }

            if (lease is { } held)
            {
                writer.WriteNumber("lease"u8, held);
            }

            writer.WriteStartArray("items"u8);
            foreach (var item in items)
            {
                writer.WriteRawValue(item, skipInputValidation: true);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static ForwardedRequest ReadRequest(ReadOnlyMemory<byte> utf8) =>
        JsonSerializer.Deserialize(utf8.Span, _request) ?? throw new JsonException("The request is empty.");

    public static byte[] WriteAnswer(ForwardedAnswer answer) => JsonSerializer.SerializeToUtf8Bytes(answer, _answer);

    public static ForwardedAnswer ReadAnswer(ReadOnlyMemory<byte> utf8) =>
        JsonSerializer.Deserialize(utf8.Span, _answer) ?? throw new JsonException("The answer is empty.");

    /// <summary>The observations of a request, for <paramref name="partition"/>.</summary>
    public static List<IngestItem> Items(ForwardedRequest request, int partition, IIngestReceiver receiver)
    {
        var items = new List<IngestItem>(request.Items.Count);
        foreach (var o in request.Items)
        {
            items.Add(new IngestItem
            {
                Id = o.Id,
                Kind = o.Kind,
                Device = o.Dev is { } device ? DeviceId.From(device) : null,
                Server = o.Srv is { } server ? ServerId.From(server) : null,
                Target = o.Dev ?? o.Srv ?? throw new JsonException("An observation has no target."),
                Partition = partition,
                Property = o.Kind == ObservationKind.Property ? PropertyPath.FromTrusted(o.Path!) : default,
                Value = o.Value ?? default,
                Quality = o.Quality,
                Event = o.Kind == ObservationKind.Event ? EventPath.FromTrusted(o.Path!) : default,
                Payload = o.Payload,
                Severity = o.Severity,
                Health = o.Health,
                ReceivedTime = o.Ts,
                SourceTime = o.Src,
                DriftedSourceTime = o.Drifted,
                Connection = ConnectionId.From(request.Connection),
                Command = o.Command is { } command ? CommandId.From(command) : null,
                Replayed = o.Replayed,
                Script = o.Script,
                Call = receiver,
            });
        }

        return items;
    }
}
