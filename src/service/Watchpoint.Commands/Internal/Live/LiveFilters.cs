using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Internal.Live;

/// <summary>Filter parsing and the per-topic sequence shared by the command topics (spec CMD §11).</summary>
internal static class LiveFilters
{
    /// <summary>The most ids a <c>deviceIds</c> or <c>ids</c> filter may hold.</summary>
    public const int MaxIds = 500;

    /// <summary>The most items a snapshot holds (the newest).</summary>
    public const int MaxSnapshot = 1_000;

    /// <summary>Reads an array of ids at <paramref name="name"/>; <see langword="null"/> when absent.</summary>
    public static HashSet<Guid>? Ids(JsonElement filter, string name, out Error? error)
    {
        error = null;
        if (filter.ValueKind != JsonValueKind.Object || !filter.TryGetProperty(name, out var array))
        {
            return null;
        }

        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxIds)
        {
            error = ApiErrors.LiveFilterInvalid([FieldError.Create("/" + name, array.ValueKind == JsonValueKind.Array ? CommonErrorCodes.ValueOutOfRange : CommonErrorCodes.ValueInvalidFormat)]);
            return null;
        }

        var ids = new HashSet<Guid>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var id))
            {
                error = ApiErrors.LiveFilterInvalid([FieldError.Create("/" + name, CommonErrorCodes.ValueInvalidFormat)]);
                return null;
            }

            ids.Add(id);
        }

        return ids;
    }

    /// <summary>Whether <paramref name="filter"/> has <c>"<paramref name="name"/>": true</c>.</summary>
    public static bool Flag(JsonElement filter, string name) =>
        filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>A per-node sequence whose deltas reach every sink in sequence order (no resume: the topics resend a snapshot).</summary>
internal sealed class LiveSequence
{
    private readonly Lock _gate = new();
    private long _value;

    public long Current
    {
        get
        {
            lock (_gate)
            {
                return _value;
            }
        }
    }

    /// <summary>Takes the next sequence and runs <paramref name="send"/> with it, so that concurrent deltas stay ordered.</summary>
    public void Next(Action<long> send)
    {
        lock (_gate)
        {
            send(++_value);
        }
    }
}
