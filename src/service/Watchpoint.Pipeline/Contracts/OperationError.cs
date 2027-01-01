using System.Globalization;
using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>An <see cref="Error"/> in the answer of an operation (spec PIP §8.3).</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Code">The code.</param>
/// <param name="Args">The message arguments: texts, numbers, booleans and lists of texts.</param>
/// <param name="Fields">The field errors.</param>
/// <param name="Detail">The detail for developers.</param>
public sealed record OperationError(
    ErrorKind Kind, string Code, IReadOnlyDictionary<string, JsonElement>? Args = null, IReadOnlyList<OperationFieldError>? Fields = null, string? Detail = null)
{
    /// <summary>Takes an error down.</summary>
    /// <param name="error">The error.</param>
    /// <returns>What travels.</returns>
    public static OperationError From(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new OperationError(error.Kind, error.Code.Value, Write(error.Args),
            [.. error.FieldErrors.Select(f => new OperationFieldError(f.Path, f.Code.Value, Write(f.Args)))], error.DeveloperDetail);
    }

    /// <summary>The error again.</summary>
    /// <returns>The error.</returns>
    public Error ToError() => new()
    {
        Kind = Kind,
        Code = ErrorCode.FromTrusted(Code),
        Args = Read(Args),
        FieldErrors = [.. (Fields ?? []).Select(f => new FieldError(f.Path, ErrorCode.FromTrusted(f.Code), Read(f.Args)))],
        DeveloperDetail = Detail,
    };

    private static Dictionary<string, JsonElement> Write(IReadOnlyDictionary<string, object?> args) => args.ToDictionary(a => a.Key, a => a.Value switch
    {
        null => JsonElement.Parse("null"),
        bool value => JsonElement.Parse(value ? "true" : "false"),
        int or long or double or decimal => JsonElement.Parse(string.Create(CultureInfo.InvariantCulture, $"{a.Value}")),
        DateTimeOffset value => JsonElement.Parse(Quote(ArgumentText.Of(value)!)),
        IReadOnlyList<string> values => JsonElement.Parse("[" + string.Join(',', values.Select(Quote)) + "]"),
        var value => JsonElement.Parse(Quote(string.Create(CultureInfo.InvariantCulture, $"{value}"))),
    });

    private static Dictionary<string, object?> Read(IReadOnlyDictionary<string, JsonElement>? args) => (args ?? new Dictionary<string, JsonElement>()).ToDictionary(
        a => a.Key,
        a => a.Value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => a.Value.TryGetInt64(out var whole) ? whole : a.Value.GetDecimal(),
            JsonValueKind.Array => a.Value.EnumerateArray().Select(v => v.GetString()!).ToArray(),
            _ => (object?)a.Value.GetString(),
        });

    private static string Quote(string text) => "\"" + JsonEncodedText.Encode(text) + "\"";
}

/// <summary>A field error in the answer of an operation.</summary>
/// <param name="Path">The path.</param>
/// <param name="Code">The code.</param>
/// <param name="Args">The message arguments.</param>
public sealed record OperationFieldError(string Path, string Code, IReadOnlyDictionary<string, JsonElement>? Args = null);
