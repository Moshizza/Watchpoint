using System.Globalization;

namespace Watchpoint.Integration.Modbus.Mapping;

/// <summary>Works out the address expressions of a template: whole numbers, <c>index</c>, <c>+ - * /</c> and parentheses.</summary>
internal ref struct AddressExpression
{
    /// <summary>More nobody needs; it also bounds how deep the parentheses go.</summary>
    private const int MaxLength = 200;

    private readonly int _index;
    private ReadOnlySpan<char> _rest;

    private AddressExpression(ReadOnlySpan<char> text, int index)
    {
        _rest = text;
        _index = index;
    }

    /// <summary>Works an expression out.</summary>
    /// <param name="text">The expression without its braces.</param>
    /// <param name="index">The value of <c>index</c>.</param>
    /// <returns>The value, or null when it is no expression or has none that fits.</returns>
    public static int? Evaluate(ReadOnlySpan<char> text, int index)
    {
        if (text.Length > MaxLength)
        {
            return null;
        }

        try
        {
            var expression = new AddressExpression(text, index);
            var value = expression.Sum();
            return expression.Next() == '\0' ? checked((int)value) : null;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or DivideByZeroException)
        {
            return null;
        }
    }

    private long Sum()
    {
        var value = Product();
        while (Next() is var sign and ('+' or '-'))
        {
            Skip();
            value = checked(sign == '+' ? value + Product() : value - Product());
        }

        return value;
    }

    private long Product()
    {
        var value = Factor();
        while (Next() is var sign and ('*' or '/'))
        {
            Skip();
            value = checked(sign == '*' ? value * Factor() : value / Factor());
        }

        return value;
    }

    private long Factor()
    {
        switch (Next())
        {
            case '-':
                Skip();
                return checked(-Factor());
            case '(':
                Skip();
                var value = Sum();
                if (Next() != ')')
                {
                    throw new FormatException();
                }

                Skip();
                return value;
            case >= '0' and <= '9':
                var digits = _rest.IndexOfAnyExceptInRange('0', '9') is var end and >= 0 ? end : _rest.Length;
                var number = long.Parse(_rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture);
                _rest = _rest[digits..];
                return number;
            default:
                if (!_rest.StartsWith("index", StringComparison.OrdinalIgnoreCase))
                {
                    throw new FormatException();
                }

                _rest = _rest["index".Length..];
                return _index;
        }
    }

    /// <summary>The next character that says something, or NUL at the end.</summary>
    private char Next()
    {
        _rest = _rest.TrimStart();
        return _rest.IsEmpty ? '\0' : _rest[0];
    }

    private void Skip() => _rest = _rest[1..];
}
