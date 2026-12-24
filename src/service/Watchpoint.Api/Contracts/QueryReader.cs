using System.Globalization;
using Microsoft.AspNetCore.Http;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Contracts;

/// <summary>Reads typed query parameters and collects their field errors on <c>/query/&lt;name&gt;</c>. An empty parameter is an absent one.</summary>
/// <param name="query">The query of the request.</param>
public sealed class QueryReader(IQueryCollection query)
{
    private readonly List<FieldError> _errors = [];

    /// <summary>Gets the field errors so far.</summary>
    public IReadOnlyList<FieldError> Errors => _errors;

    /// <summary>Reads a text.</summary>
    /// <param name="name">The parameter.</param>
    /// <returns>The text, or <see langword="null"/>.</returns>
    public string? Text(string name) => query[name].FirstOrDefault() is { Length: > 0 } text ? text : null;

    /// <summary>Reads a value.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="name">The parameter.</param>
    /// <param name="expected">The expected format, named in the error.</param>
    /// <param name="parse">Parses the text; <see langword="null"/> when it is not one.</param>
    /// <returns>The value, or <see langword="null"/> when absent or wrong.</returns>
    public T? One<T>(string name, string expected, Func<string, T?> parse)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(parse);
        if (Text(name) is not { } text)
        {
            return null;
        }

        var value = parse(text);
        if (value is null)
        {
            _errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, expected));
        }

        return value;
    }

    /// <summary>Reads a list, repeated or comma-separated.</summary>
    /// <typeparam name="T">The type of the values.</typeparam>
    /// <param name="name">The parameter.</param>
    /// <param name="expected">The expected format, named in the error.</param>
    /// <param name="max">The most values.</param>
    /// <param name="parse">Parses one text; <see langword="null"/> when it is not one.</param>
    /// <returns>The values, or <see langword="null"/> when absent.</returns>
    public IReadOnlyList<T>? Many<T>(string name, string expected, int max, Func<string, T?> parse)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(parse);
        List<T> values = [];
        foreach (var text in query[name].SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (parse(text) is { } value)
            {
                values.Add(value);
            }
            else
            {
                _errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, expected));
            }
        }

        if (values.Count > max)
        {
            _errors.Add(CommonErrors.TooLongAt("/query/" + name, max));
        }

        return values.Count == 0 ? null : values;
    }

    /// <summary>Reads a time that must be given.</summary>
    /// <param name="name">The parameter.</param>
    /// <returns>The time in UTC (the default when absent or wrong: check <see cref="Errors"/>).</returns>
    public DateTimeOffset RequiredTime(string name)
    {
        if (Text(name) is null)
        {
            _errors.Add(CommonErrors.RequiredAt("/query/" + name));
            return default;
        }

        return One(name, "date-time", t => DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : (DateTimeOffset?)null) ?? default;
    }

    /// <summary>Reads a flag, <c>true</c> or <c>false</c>.</summary>
    /// <param name="name">The parameter.</param>
    /// <returns>The flag, or <see langword="null"/>.</returns>
    public bool? Flag(string name) => One(name, "boolean", t => bool.TryParse(t, out var flag) ? flag : (bool?)null);

    /// <summary>Parses an id.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The id, or <see langword="null"/>.</returns>
    public static Guid? Uuid(string text) => Guid.TryParse(text, out var id) ? id : null;

    /// <summary>Parses the name of an enum value, in any case; a number is not one.</summary>
    /// <typeparam name="T">The enum.</typeparam>
    /// <param name="text">The text.</param>
    /// <returns>The value, or <see langword="null"/>.</returns>
    public static T? Name<T>(string text)
        where T : struct, Enum =>
        Enum.TryParse<T>(text, ignoreCase: true, out var value) && Enum.IsDefined(value) && !long.TryParse(text, out _) ? value : null;
}
