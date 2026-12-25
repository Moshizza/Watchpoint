using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>Body of <c>automation.startRequested</c>: a trigger that matched (spec AUT §6). The record's id is the id of the run.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Version">The version whose trigger matched.</param>
/// <param name="At">When the reason happened, for the age of the start.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Cause">The run whose command led here, if one did.</param>
internal sealed record StartRequestedBody(AutomationId Automation, long Version, DateTimeOffset At, IReadOnlyDictionary<string, WpValue> Trigger, AutomationRunId? Cause = null);

/// <summary>The records of the automations.</summary>
internal static class AutomationRecords
{
    /// <summary>A trigger matched.</summary>
    public const string StartRequested = "automation.startRequested";

    /// <summary>Gets the JSON of the records.</summary>
    public static JsonSerializerOptions Json { get; } = WatchpointJson.Create(JsonProfile.Log, AutomationJsonContext.Default);

    /// <summary>Makes the records known to the log.</summary>
    /// <param name="registry">The registry of record kinds.</param>
    public static void Register(ILogRecordTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(StartRequested, 1, (JsonTypeInfo<StartRequestedBody>)Json.GetTypeInfo(typeof(StartRequestedBody)));
    }

    /// <summary>
    /// The run a trigger record starts: made from the record and the automation, so that a record handled twice (a replay, another node) asks for the
    /// same run twice. A UUIDv7 with the time of the record.
    /// </summary>
    /// <param name="automation">The automation.</param>
    /// <param name="record">The trigger record.</param>
    /// <returns>The run.</returns>
    public static AutomationRunId RunOf(AutomationId automation, LogEnvelope record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{automation.Value:N}|{record.Id:N}"));
        var bytes = new byte[16];
        var ms = record.Ts.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(ms >> (8 * (5 - i)));
        }

        hash.AsSpan(0, 10).CopyTo(bytes.AsSpan(6));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return AutomationRunId.From(new Guid(bytes, bigEndian: true));
    }
}

/// <summary>Source-generated JSON of the automation records.</summary>
[JsonSerializable(typeof(StartRequestedBody))]
internal sealed partial class AutomationJsonContext : JsonSerializerContext;
