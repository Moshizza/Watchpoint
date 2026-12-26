using System.Globalization;
using System.Text;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Orders;

/// <summary>
/// Orders of the ERP as CSV (RFC 4180, comma or semicolon): a header with the names of <see cref="_columns"/> in any order, then one line for
/// each product. Lines with the same order number are one order.
/// </summary>
internal static class OrderCsv
{
    private static readonly string[] _columns = ["order", "customer", "partner", "model", "until", "site", "product", "quantity"];
    private const string Countries = "countries"; // the only one that may be missing

    public static Outcome<IReadOnlyList<NewOrder>> Read(string text)
    {
        var lines = Split(text.TrimStart('\uFEFF'));
        if (lines is not [var header, ..])
        {
            return Problems.CsvInvalid;
        }

        var names = header.Fields.Select(f => f.Trim().ToLowerInvariant()).ToList();
        if (!_columns.All(names.Contains) || names.Except(_columns).Any(n => n != Countries) || names.Distinct().Count() != names.Count)
        {
            return Problems.CsvInvalid with { Lines = [new(header.Line, "columns")] };
        }

        var errors = new List<LineError>();
        var orders = new Dictionary<string, NewOrder>(StringComparer.Ordinal);
        foreach (var (line, fields) in lines.Skip(1))
        {
            if (fields.Count != names.Count)
            {
                errors.Add(new(line, "columns"));
                continue;
            }

            string Field(string name) => fields[names.IndexOf(name)].Trim();
            if (!Enum.TryParse<LicenceModelKind>(Field("model"), ignoreCase: true, out var model) || !Enum.IsDefined(model) || !Field("model").All(char.IsAsciiLetter))
            {
                errors.Add(new(line, "model"));
            }
            else if (!DateOnly.TryParseExact(Field("until"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until))
            {
                errors.Add(new(line, "until"));
            }
            else if (!int.TryParse(Field("quantity"), NumberStyles.None, CultureInfo.InvariantCulture, out var quantity))
            {
                errors.Add(new(line, "quantity"));
            }
            else if (!int.TryParse(Field("site") is { Length: > 0 } given ? given : "1", NumberStyles.None, CultureInfo.InvariantCulture, out var site))
            {
                errors.Add(new(line, "site"));
            }
            else
            {
                var head = new NewOrder(Field("order"), Field("customer"), model, until, [], Field("partner") is { Length: > 0 } partner ? partner : null, names.Contains(Countries) ? Field(Countries) : null);
                var order = orders.TryGetValue(head.Number, out var known) ? known : orders[head.Number] = head with { Lines = new List<NewOrderLine>() };
                if (order with { Lines = head.Lines } != head)
                {
                    errors.Add(new(line, "order")); // two lines of one order that do not agree
                }

                ((List<NewOrderLine>)order.Lines).Add(new(Field("product"), quantity, site, line));
            }
        }

        return errors.Count > 0 ? Problems.CsvInvalid with { Lines = errors } : orders.Values.ToList();
    }

    // Fields may be quoted and then hold separators, quotes and line ends. Empty lines are left out.
    private static List<(int Line, List<string> Fields)> Split(string text)
    {
        var separator = text.AsSpan(0, Math.Max(text.IndexOf('\n', StringComparison.Ordinal), 0)).Contains(';') ? ';' : ',';
        var result = new List<(int, List<string>)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var (line, start, quoted) = (1, 1, false);
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : '\n';
            if (quoted && i < text.Length)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append(text[++i]);
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (c == separator || c == '\n')
            {
                fields.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                if (c == '\n')
                {
                    if (fields is not [""])
                    {
                        result.Add((start, fields));
                    }

                    fields = [];
                    start = line + 1;
                }
            }
            else
            {
                field.Append(c);
            }

            line += c == '\n' ? 1 : 0;
        }

        return result;
    }
}
