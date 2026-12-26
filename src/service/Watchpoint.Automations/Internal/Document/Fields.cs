using System.Globalization;
using System.Text.Json;
using System.Xml;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Validation;

namespace Watchpoint.Automations.Internal.Document;

/// <summary>Reads the members of a JSON object and notes what is wrong with them, each problem with the JSON pointer of the value.</summary>
/// <param name="element">The object.</param>
/// <param name="path">Its JSON pointer.</param>
/// <param name="problems">Where problems go.</param>
internal sealed class Fields(JsonElement element, string path, List<Problem> problems)
{
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);

    /// <summary>Gets the JSON pointer of the object.</summary>
    public string Path => path;

    /// <summary>Creates a problem that prevents publishing.</summary>
    /// <param name="code">The code.</param>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="args">The arguments.</param>
    /// <returns>The problem.</returns>
    public static Problem Error(string code, string? path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Error, code, args.ToDictionary(a => a.Name, a => Plain(a.Value), StringComparer.Ordinal), null, path, []);

    /// <summary>The JSON pointer of a member.</summary>
    /// <param name="name">The member.</param>
    /// <returns>The pointer.</returns>
    public string At(string name) => JsonPointer.Append(path, name);

    /// <summary>Notes a problem of a member.</summary>
    /// <param name="code">The code.</param>
    /// <param name="name">The member.</param>
    /// <param name="args">The arguments.</param>
    public void Refuse(string code, string name, params (string Name, object? Value)[] args) => problems.Add(Error(code, At(name), args));

    /// <summary>Notes a problem.</summary>
    /// <param name="problem">The problem.</param>
    public void Add(Problem problem) => problems.Add(problem);

    /// <summary>Gets a member.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether its absence is a problem.</param>
    /// <returns>The value, or <see langword="null"/>.</returns>
    public JsonElement? Get(string name, bool required = false)
    {
        _known.Add(name);
        if (element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return value;
        }

        if (required)
        {
            Refuse(CommonErrorCodes.ValueRequired.Value, name);
        }

        return null;
    }

    /// <summary>Gets a text.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether it must be there.</param>
    /// <param name="maxLength">The most characters.</param>
    /// <returns>The text, or <see langword="null"/>.</returns>
    public string? Text(string name, bool required = false, int maxLength = 200)
    {
        if (Get(name, required) is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return Format<string>(name, "string");
        }

        var text = value.GetString()!;
        if (text.Length > maxLength)
        {
            Refuse(CommonErrorCodes.ValueTooLong.Value, name, ("max", maxLength));
            return null;
        }

        if (text.Length == 0 && required)
        {
            Refuse(CommonErrorCodes.ValueRequired.Value, name);
            return null;
        }

        return text;
    }

    /// <summary>Gets a text that may hold placeholders.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether it must be there.</param>
    /// <param name="maxLength">The most characters.</param>
    /// <returns>The template, or <see langword="null"/>.</returns>
    public TextTemplate? Template(string name, bool required = false, int maxLength = 500) =>
        Text(name, required, maxLength) is not { } text ? null : TextTemplate.Parse(text) ?? Format<TextTemplate>(name, "{{name}}");

    /// <summary>Gets one of a few words.</summary>
    /// <typeparam name="T">The enumeration; the words are its names in camel case.</typeparam>
    /// <param name="name">The member.</param>
    /// <param name="fallback">The value when it is missing; <see langword="null"/>: it must be there.</param>
    /// <returns>The value, or <see langword="null"/> with a problem.</returns>
    public T? Word<T>(string name, T? fallback = null)
        where T : struct, Enum
    {
        if (Get(name, fallback is null) is not { } value)
        {
            return fallback;
        }

        return Read<T>(value) ?? NotAllowed<T>(At(name));
    }

    /// <summary>Gets a list of a few words.</summary>
    /// <typeparam name="T">The enumeration.</typeparam>
    /// <param name="name">The member.</param>
    /// <param name="allowed">The values this list may have; empty: all.</param>
    /// <returns>The values, or <see langword="null"/> when the list is missing, empty or wrong.</returns>
    public IReadOnlyList<T>? Words<T>(string name, params T[] allowed)
        where T : struct, Enum
    {
        List<T> words = [];
        foreach (var (item, at) in Items(name, required: true, needsOne: true))
        {
            if (Read<T>(item) is { } word && (allowed.Length == 0 || allowed.Contains(word)))
            {
                words.Add(word);
            }
            else
            {
                NotAllowed(at, allowed);
            }
        }

        return words.Count == 0 ? null : [.. words.Distinct()];
    }

    /// <summary>Gets yes or no.</summary>
    /// <param name="name">The member.</param>
    /// <param name="fallback">The value when it is missing.</param>
    /// <returns>The value.</returns>
    public bool Flag(string name, bool fallback = false) => Get(name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        null => fallback,
        _ => Format<object>(name, "boolean") is not null,
    };

    /// <summary>Gets a whole number.</summary>
    /// <param name="name">The member.</param>
    /// <param name="fallback">The value when it is missing or wrong.</param>
    /// <param name="min">The least.</param>
    /// <param name="max">The most.</param>
    /// <returns>The number.</returns>
    public int Number(string name, int fallback, int min, int max)
    {
        if (Get(name) is not { } value)
        {
            return fallback;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            Format<string>(name, "integer");
            return fallback;
        }

        if (number < min || number > max)
        {
            Refuse(CommonErrorCodes.ValueOutOfRange.Value, name, ("min", min), ("max", max));
            return fallback;
        }

        return number;
    }

    /// <summary>Gets a number that must be there.</summary>
    /// <param name="name">The member.</param>
    /// <param name="min">The least.</param>
    /// <param name="max">The most.</param>
    /// <returns>The number, or <see langword="null"/>.</returns>
    public double? Real(string name, double min, double max)
    {
        if (Get(name, required: true) is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
        {
            Format<string>(name, "number");
            return null;
        }

        if (!(number >= min && number <= max))
        {
            Refuse(CommonErrorCodes.ValueOutOfRange.Value, name, ("min", min), ("max", max));
            return null;
        }

        return number;
    }

    /// <summary>Gets a duration (ISO 8601).</summary>
    /// <param name="name">The member.</param>
    /// <param name="fallback">The value when it is missing or wrong.</param>
    /// <param name="min">The shortest.</param>
    /// <param name="max">The longest.</param>
    /// <returns>The duration.</returns>
    public TimeSpan Duration(string name, TimeSpan fallback, TimeSpan min, TimeSpan max)
    {
        if (Get(name) is not { } value)
        {
            return fallback;
        }

        if (value.ValueKind != JsonValueKind.String || !TryDuration(value.GetString()!, out var duration))
        {
            Format<string>(name, "ISO 8601 duration");
            return fallback;
        }

        if (duration < min || duration > max)
        {
            Refuse(CommonErrorCodes.ValueOutOfRange.Value, name, ("min", XmlConvert.ToString(min)), ("max", XmlConvert.ToString(max)));
            return fallback;
        }

        return duration;
    }

    /// <summary>Gets an object.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether it must be there.</param>
    /// <returns>Its members, or <see langword="null"/>.</returns>
    public Fields? Object(string name, bool required = false) => Get(name, required) switch
    {
        { ValueKind: JsonValueKind.Object } value => new Fields(value, At(name), problems),
        null => null,
        _ => Format<Fields>(name, "object"),
    };

    /// <summary>Gets the items of a list with their JSON pointers.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether it must be there.</param>
    /// <param name="needsOne">Whether an empty list is a problem.</param>
    /// <param name="max">The most items.</param>
    /// <returns>The items.</returns>
    public IReadOnlyList<(JsonElement Value, string Path)> Items(string name, bool required = false, bool needsOne = false, int max = 200)
    {
        if (Get(name, required) is not { } value)
        {
            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            Format<string>(name, "array");
            return [];
        }

        var count = value.GetArrayLength();
        if ((needsOne && count == 0) || count > max)
        {
            Refuse(CommonErrorCodes.ValueOutOfRange.Value, name, ("min", needsOne ? 1 : 0), ("max", max));
            return [];
        }

        return [.. value.EnumerateArray().Select((item, i) => (item, At(name) + "/" + i.ToString(CultureInfo.InvariantCulture)))];
    }

    /// <summary>Gets the items of a list of objects.</summary>
    /// <param name="name">The member.</param>
    /// <param name="required">Whether it must be there.</param>
    /// <param name="max">The most items.</param>
    /// <returns>The members of each.</returns>
    public IReadOnlyList<Fields> Objects(string name, bool required = false, int max = 200)
    {
        List<Fields> objects = [];
        foreach (var (item, at) in Items(name, required, max: max))
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                objects.Add(new Fields(item, at, problems));
            }
            else
            {
                problems.Add(Error(CommonErrorCodes.ValueInvalidFormat.Value, at, ("expected", "object")));
            }
        }

        return objects;
    }

    /// <summary>Notes every member nobody asked for: a misspelt one would silently do nothing.</summary>
    public void Done()
    {
        foreach (var member in element.EnumerateObject().Where(m => !_known.Contains(m.Name)))
        {
            Refuse(CommonErrorCodes.ValueNotAllowed.Value, member.Name, ("allowed", _known.Order(StringComparer.Ordinal).ToList()));
        }
    }

    /// <summary>Notes that a member has the wrong form.</summary>
    /// <typeparam name="T">The type expected.</typeparam>
    /// <param name="name">The member.</param>
    /// <param name="expected">The form expected.</param>
    /// <returns><see langword="null"/>.</returns>
    public T? Format<T>(string name, string expected)
        where T : class
    {
        Refuse(CommonErrorCodes.ValueInvalidFormat.Value, name, ("expected", expected));
        return null;
    }

    /// <summary>An argument as a draft stores it: a text, a number, yes or no, or a list of texts (CFG §6.1).</summary>
    private static object? Plain(object? value) => value switch
    {
        null or string or int or long or double or decimal or bool => value,
        System.Collections.IEnumerable list => list.Cast<object?>().Select(i => Convert.ToString(i, CultureInfo.InvariantCulture) ?? string.Empty).ToList(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static T? Read<T>(JsonElement value)
        where T : struct, Enum =>
        value.ValueKind == JsonValueKind.String && Enum.GetValues<T>().Where(v => Camel(v) == value.GetString()).ToList() is [var found] ? found : null;

    private static string Camel<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static bool TryDuration(string text, out TimeSpan duration)
    {
        try
        {
            duration = XmlConvert.ToTimeSpan(text);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            duration = default;
            return false;
        }
    }

    private T? NotAllowed<T>(string at, params T[] allowed)
        where T : struct, Enum
    {
        problems.Add(Error(CommonErrorCodes.ValueNotAllowed.Value, at, ("allowed", (allowed.Length == 0 ? Enum.GetValues<T>() : allowed).Select(Camel).ToList())));
        return null;
    }
}
