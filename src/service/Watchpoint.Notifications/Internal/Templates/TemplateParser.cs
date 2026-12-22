namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>A node of a parsed template.</summary>
internal abstract record TemplateNode(int Line);

/// <summary>Literal text.</summary>
internal sealed record TextNode(string Text, int Line) : TemplateNode(Line);

/// <summary>A placeholder <c>{{path | filter | filter:arg}}</c>.</summary>
internal sealed record VariableNode(string Path, IReadOnlyList<TemplateFilter> Filters, int Line) : TemplateNode(Line);

/// <summary>A section <c>{{#path}}…{{/path}}</c> (or inverted <c>{{^path}}</c>).</summary>
internal sealed record SectionNode(string Path, bool Inverted, IReadOnlyList<TemplateNode> Children, int Line) : TemplateNode(Line);

/// <summary>A filter with its optional argument.</summary>
internal sealed record TemplateFilter(string Name, string? Argument);

/// <summary>The result of parsing: the nodes and the syntax problems.</summary>
internal sealed record ParsedTemplate(IReadOnlyList<TemplateNode> Nodes, IReadOnlyList<Contracts.Templates.TemplateProblem> Problems);

/// <summary>Parses the mustache-like syntax of spec NOT §6.2. Never throws: syntax problems are reported with their line.</summary>
internal static class TemplateParser
{
    public static readonly IReadOnlySet<string> KnownFilters = new HashSet<string>(StringComparer.Ordinal) { "upper", "lower", "truncate", "time", "date", "duration" };

    public static ParsedTemplate Parse(string? template)
    {
        var problems = new List<Contracts.Templates.TemplateProblem>();
        var root = new List<TemplateNode>();
        var stack = new Stack<(string Path, bool Inverted, int Line, List<TemplateNode> Children)>();
        var current = root;
        var text = template ?? string.Empty;
        var position = 0;
        var line = 1;
        while (position < text.Length)
        {
            var open = text.IndexOf("{{", position, StringComparison.Ordinal);
            if (open < 0)
            {
                current.Add(new TextNode(text[position..], line));
                break;
            }

            if (open > position)
            {
                var literal = text[position..open];
                current.Add(new TextNode(literal, line));
                line += Count(literal);
            }

            var close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                problems.Add(new(text[open..Math.Min(text.Length, open + 20)], line, "syntax"));
                current.Add(new TextNode(text[open..], line));
                break;
            }

            var tag = text[(open + 2)..close].Trim();
            var tagLine = line;
            line += Count(text[open..(close + 2)]);
            position = close + 2;
            if (tag.Length == 0)
            {
                problems.Add(new("{{}}", tagLine, "syntax"));
                continue;
            }

            switch (tag[0])
            {
                case '#':
                case '^':
                    var path = tag[1..].Trim();
                    if (!IsPath(path))
                    {
                        problems.Add(new(tag, tagLine, "syntax"));
                    }

                    stack.Push((path, tag[0] == '^', tagLine, current));
                    current = [];
                    break;
                case '/':
                    var closing = tag[1..].Trim();
                    if (stack.Count == 0)
                    {
                        problems.Add(new(closing, tagLine, "unexpected_close"));
                        break;
                    }

                    var (openPath, inverted, openLine, parent) = stack.Pop();
                    if (!string.Equals(openPath, closing, StringComparison.Ordinal) && closing != "…" && closing.Length > 0)
                    {
                        problems.Add(new(closing, tagLine, "unexpected_close"));
                    }

                    parent.Add(new SectionNode(openPath, inverted, current, openLine));
                    current = parent;
                    break;
                case '!':
                    break;
                default:
                    current.Add(ParseVariable(tag, tagLine, problems));
                    break;
            }
        }

        while (stack.Count > 0)
        {
            var (openPath, inverted, openLine, parent) = stack.Pop();
            problems.Add(new(openPath, openLine, "unclosed"));
            parent.Add(new SectionNode(openPath, inverted, current, openLine));
            current = parent;
        }

        return new ParsedTemplate(root, problems);
    }

    private static VariableNode ParseVariable(string tag, int line, List<Contracts.Templates.TemplateProblem> problems)
    {
        var parts = tag.Split('|', StringSplitOptions.TrimEntries);
        var path = parts[0];
        if (!IsPath(path))
        {
            problems.Add(new(path, line, "syntax"));
        }

        var filters = new List<TemplateFilter>();
        foreach (var part in parts.Skip(1))
        {
            var colon = part.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? part : part[..colon].Trim();
            var argument = colon < 0 ? null : part[(colon + 1)..].Trim();
            if (!KnownFilters.Contains(name) || (name == "truncate" && !int.TryParse(argument, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
            {
                problems.Add(new(path + " | " + part, line, "filter"));
            }

            filters.Add(new TemplateFilter(name, argument));
        }

        return new VariableNode(path, filters, line);
    }

    private static bool IsPath(string path) =>
        path == "." || (path.Length > 0 && path.Split('.').All(s => s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_') && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')));

    private static int Count(string s)
    {
        var n = 0;
        foreach (var c in s)
        {
            if (c == '\n')
            {
                n++;
            }
        }

        return n;
    }
}
