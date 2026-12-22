using Watchpoint.Notifications.Contracts.Templates;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// Validates templates at save time (spec NOT §6.2): syntax, filters, and placeholders unknown to the documented model of the kind, each
/// with its line. A placeholder inside a section may be relative to the section's items or to the root.
/// </summary>
/// <param name="schemas">The documented models.</param>
internal sealed class TemplateValidator(ModelSchemas schemas)
{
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
        return problems;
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
