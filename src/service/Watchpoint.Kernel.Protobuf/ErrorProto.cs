using System.Globalization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Kernel.Protobuf;

/// <summary>
/// Conversions of errors and message arguments (spec K §5.4) to their protobuf form. Entity ids arrive as <see cref="Guid"/>
/// and string ids as <see cref="string"/>: they render the same, the id type is not kept.
/// </summary>
public static class ErrorProto
{
    /// <summary>Encodes arguments.</summary>
    /// <param name="args">The arguments.</param>
    /// <returns>The protobuf message.</returns>
    public static Args ToProto(IReadOnlyDictionary<string, object?> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var message = new Args();
        foreach (var (name, value) in args)
        {
            if (value is not null)
            {
                message.Entries.Add(name, ToArg(value));
            }
        }

        return message;
    }

    /// <summary>Decodes arguments.</summary>
    /// <param name="args">The protobuf message (<see langword="null"/> gives none).</param>
    /// <returns>The arguments.</returns>
    /// <exception cref="FormatException">An argument is not valid.</exception>
    public static IReadOnlyDictionary<string, object?> ToArgs(this Args? args)
    {
        if (args is null || args.Entries.Count == 0)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, arg) in args.Entries)
        {
            result[name] = FromArg(arg);
        }

        return result;
    }

    /// <summary>Encodes an error.</summary>
    /// <param name="error">The error.</param>
    /// <returns>The protobuf message.</returns>
    public static ErrorValue ToProto(this Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var message = new ErrorValue { Code = error.Code.Value, Kind = error.Kind.ToString(), Args = ToProto(error.Args), DeveloperDetail = error.DeveloperDetail ?? string.Empty };
        foreach (var field in error.FieldErrors)
        {
            message.FieldErrors.Add(new FieldErrorValue { Path = field.Path, Code = field.Code.Value, Args = ToProto(field.Args) });
        }

        return message;
    }

    /// <summary>Decodes an error. An unknown kind becomes <see cref="ErrorKind.Internal"/>.</summary>
    /// <param name="error">The protobuf message.</param>
    /// <returns>The error.</returns>
    /// <exception cref="FormatException">The code or an argument is not valid.</exception>
    public static Error ToError(this ErrorValue error)
    {
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            return new Error
            {
                Code = Code(error.Code),
                Kind = Enum.TryParse<ErrorKind>(error.Kind, out var kind) && Enum.IsDefined(kind) ? kind : ErrorKind.Internal,
                Args = error.Args.ToArgs(),
                FieldErrors = [.. error.FieldErrors.Select(f => new FieldError(f.Path, Code(f.Code), f.Args.ToArgs()))],
                DeveloperDetail = error.DeveloperDetail.Length == 0 ? null : error.DeveloperDetail,
            };
        }
        catch (ArgumentException ex)
        {
            throw new FormatException($"Invalid error {error.Code}: {ex.Message}", ex);
        }
    }

    private static ErrorCode Code(string code) =>
        ErrorCode.Parse(code).TryGetValue(out var parsed, out _) ? parsed : throw new FormatException($"Invalid error code '{code}'.");

    private static Arg ToArg(object value) => value switch
    {
        string s => new Arg { StringArg = s },
        int i => new Arg { IntArg = i },
        long l => new Arg { LongArg = l },
        double d => new Arg { DoubleArg = d },
        decimal m => new Arg { DecimalArg = m.ToString(CultureInfo.InvariantCulture) },
        bool b => new Arg { BoolArg = b },
        DateTimeOffset t => new Arg { TimestampUs = WpValueProto.ToMicroseconds(t) },
        Guid g => new Arg { GuidArg = g.ToString("D") },
        IReadOnlyList<string> list => new Arg { StringsArg = new StringList { Items = { list } } },
        _ when EntityIdValue(value) is { } id => new Arg { GuidArg = id.ToString("D") },
        _ => new Arg { StringArg = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty },
    };

    private static object FromArg(Arg arg)
    {
        try
        {
            return arg.KindCase switch
            {
                Arg.KindOneofCase.StringArg => arg.StringArg,
                Arg.KindOneofCase.IntArg => arg.IntArg,
                Arg.KindOneofCase.LongArg => arg.LongArg,
                Arg.KindOneofCase.DoubleArg => arg.DoubleArg,
                Arg.KindOneofCase.DecimalArg => decimal.Parse(arg.DecimalArg, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture),
                Arg.KindOneofCase.BoolArg => arg.BoolArg,
                Arg.KindOneofCase.TimestampUs => WpValueProto.FromMicroseconds(arg.TimestampUs),
                Arg.KindOneofCase.GuidArg => Guid.Parse(arg.GuidArg, CultureInfo.InvariantCulture),
                Arg.KindOneofCase.StringsArg => arg.StringsArg.Items.ToArray(),
                _ => throw new FormatException("Empty argument."),
            };
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentException)
        {
            throw new FormatException($"Invalid {arg.KindCase}: {ex.Message}", ex);
        }
    }

    private static Guid? EntityIdValue(object value)
    {
        var type = value.GetType();
        var isEntityId = type.IsValueType && Array.Exists(type.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityId<>));
        return isEntityId && type.GetProperty(nameof(IEntityId<>.Value))?.GetValue(value) is Guid id ? id : null;
    }
}
