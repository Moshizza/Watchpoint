using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// Validates templates at save time (spec NOT §6.2): syntax, filters, and placeholders unknown to the documented model of the kind, each
/// with its line. A placeholder inside a section may be relative to the section's items or to the root.
/// </summary>
/// <param name="schemas">The documented models.</param>
internal sealed class TemplateValidator(ModelSchemas schemas)
{
    /// <summary>The reason of a placeholder that an SMS or a push message may not have.</summary>
    public const string PersonalReason = "personal";

    public IReadOnlyList<TemplateProblem> Validate(NotificationTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var problems = new List<TemplateProblem>();
        var paths = schemas.For(template.Kind);
        if (template.Subject is { } subject)
        {
            Check(TemplateParser.Parse(subject), paths, problems);
        }

        Check(TemplateParser.Parse(template.Body), paths, problems);
        if (template.Channel is ChannelKind.Sms or ChannelKind.Push)
        {
            // An SMS goes over the systems of others, and both stand on locked screens: no names, no free text about people.
            foreach (var text in new[] { template.Subject, template.Body })
            {
                Personal(TemplateParser.Parse(text).Nodes, paths, [], problems);
            }
        }

        return problems;
    }

    private void Personal(IReadOnlyList<TemplateNode> nodes, ModelPaths? paths, List<string> scopes, List<TemplateProblem> problems)
    {
        var personal = paths?.Personal ?? schemas.AllPersonal;
        foreach (var node in nodes)
        {
            var path = node switch { VariableNode v => v.Path, SectionNode s => s.Path, _ => null };
            if (path is null)
            {
                continue;
            }

            var full = Resolve(path, paths, scopes, personal);

            // The field itself, something in it, or a variable that prints the whole object around it.
            if (personal.Any(p => full == p || full.StartsWith(p + ".", StringComparison.Ordinal) || (node is VariableNode && p.StartsWith(full + ".", StringComparison.Ordinal))))
            {
                problems.Add(new TemplateProblem(path, node.Line, PersonalReason));
            }

            if (node is SectionNode section)
            {
                scopes.Add(full);
                Personal(section.Children, paths, scopes, problems);
                scopes.RemoveAt(scopes.Count - 1);
            }
        }
    }

    /// <summary>The path from the root: looked for from the innermost section outwards, as the renderer does.</summary>
    private static string Resolve(string path, ModelPaths? paths, List<string> scopes, IReadOnlySet<string> personal)
    {
        if (path == ".")
        {
            return scopes.Count > 0 ? scopes[^1] : path;
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            var full = scopes[i] + "." + path;
            if (paths?.Full.Contains(full) ?? personal.Contains(full))
            {
                return full;
            }
        }

        return path;
    }

    private static void Check(ParsedTemplate parsed, ModelPaths? paths, List<TemplateProblem> problems)
    {
        problems.AddRange(parsed.Problems);
        if (paths is not null)
        {
            Walk(parsed.Nodes, paths, [], problems);
        }
    }

    private static void Walk(IReadOnlyList<TemplateNode> nodes, ModelPaths paths, List<string> sections, List<TemplateProblem> problems)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case VariableNode v when !Known(v.Path, paths, sections):
                    problems.Add(new TemplateProblem(v.Path, v.Line, "unknown"));
                    break;
                case SectionNode s:
                    if (!Known(s.Path, paths, sections))
                    {
                        problems.Add(new TemplateProblem(s.Path, s.Line, "unknown"));
                    }

                    sections.Add(s.Path);
                    Walk(s.Children, paths, sections, problems);
                    sections.RemoveAt(sections.Count - 1);
                    break;
            }
        }
    }

    private static bool Known(string path, ModelPaths paths, List<string> sections)
    {
        if (path == "." || paths.Root.Contains(path))
        {
            return true;
        }

        foreach (var section in sections)
        {
            // An object section: paths relative to it; an array section: paths of its items.
            if (paths.Root.Contains(section + "." + path) || (paths.Items.TryGetValue(section, out var items) && items.Contains(path)))
            {
                return true;
            }
        }

        return false;
    }
}
