using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>One <c>[LoggerMessage(EventId = …)]</c> declaration (ARCH-10, TST §6, T0.17).</summary>
internal sealed record LoggerMessageEvent(int EventId, string File, int Line);

/// <summary>Finds every <c>[LoggerMessage(EventId = N, …)]</c>-attributed method in a module's own source.</summary>
internal static class LoggerMessageEvents
{
    public static IReadOnlyList<LoggerMessageEvent> Scan(string projectDirectory)
    {
        if (!Directory.Exists(projectDirectory))
        {
            return [];
        }

        var results = new List<LoggerMessageEvent>();
        foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            var root = tree.GetRoot();
            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                var name = attribute.Name.ToString();
                if (name is not ("LoggerMessage" or "LoggerMessageAttribute"))
                {
                    continue;
                }

                var eventIdArg = attribute.ArgumentList?.Arguments
                    .FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "EventId");
                if (eventIdArg?.Expression is LiteralExpressionSyntax { Token.Value: int eventId })
                {
                    var line = tree.GetLineSpan(attribute.Span).StartLinePosition.Line + 1;
                    results.Add(new LoggerMessageEvent(eventId, file, line));
                }
            }
        }

        return results;
    }
}
