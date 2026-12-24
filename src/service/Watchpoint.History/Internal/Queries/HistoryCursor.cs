using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Queries;

/// <summary>Keyset cursors of history pages: position (time, id), cursor version 1.</summary>
internal static class HistoryCursor
{
    private const int Version = 1;

    /// <param name="cursor">The cursor of the request.</param>
    /// <param name="binding">What the cursor was made for (<see cref="Binding"/>); another one is an invalid cursor.</param>
    public static Result<HistoryKeyset?> Decode(string? cursor, string? binding = null)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return Result.Success<HistoryKeyset?>(null);
        }

        if (!CursorCodec.Decode(cursor, Version).TryGetValue(out var decoded, out var error))
        {
            return error;
        }

        if (decoded.KeyValues.Count != (binding is null ? 1 : 2)
            || decoded.KeyValues[0].ValueKind != System.Text.Json.JsonValueKind.String
            || !DateTimeOffset.TryParse(decoded.KeyValues[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
        {
            return CommonErrors.CursorInvalid();
        }

        if (binding is not null && (decoded.KeyValues[1].ValueKind != System.Text.Json.JsonValueKind.String || decoded.KeyValues[1].GetString() != binding))
        {
            return CommonErrors.CursorInvalid();
        }

        return new HistoryKeyset(time, decoded.LastId);
    }

    public static string Encode(DateTimeOffset time, Guid id, string? binding = null) => CursorCodec.Encode(Version, binding is null ? [time] : [time, binding], id);

    /// <summary>
    /// The mark of the reader and the filters a cursor belongs to. Not of their scope or of the rules hidden from them: these may change
    /// between two pages, and are applied to every page. It protects against mistakes, not against forgery: a cursor holds a position, never a right.
    /// </summary>
    /// <param name="reader">The reader; <see langword="null"/> does not bind.</param>
    /// <param name="filters">The filters, in a fixed order.</param>
    public static string? Binding(UserId? reader, params object?[] filters)
    {
        if (reader is null)
        {
            return null;
        }

        var text = System.Text.Json.JsonSerializer.Serialize(filters.Prepend(reader.Value.Value).Select(Text));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

        static string? Text(object? value) => value switch
        {
            null => null,
            DateTimeOffset t => t.UtcTicks.ToString(CultureInfo.InvariantCulture),
            string s => s,
            System.Collections.IEnumerable list => "[" + string.Join(',', list.Cast<object?>().Select(Text).Order(StringComparer.Ordinal)) + "]",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Builds a page from up to <c>limit + 1</c> rows: the extra row only tells that more follow.</summary>
    public static Page<TOut> ToPage<TRow, TOut>(IReadOnlyList<TRow> rows, int limit, Func<TRow, DateTimeOffset> time, Func<TRow, Guid> id, Func<TRow, TOut> map, string? binding = null)
    {
        var more = rows.Count > limit;
        var kept = more ? rows.Take(limit).ToList() : rows;
        var cursor = more ? Encode(time(kept[^1]), id(kept[^1]), binding) : null;
        return new Page<TOut>([.. kept.Select(map)], cursor);
    }
}
