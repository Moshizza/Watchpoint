using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>One call of a <see cref="LiteralTarget"/>: its resolved string argument (<c>null</c> if not a compile-time
/// constant, e.g. a generated or parameterised code), for diagnostics.</summary>
internal sealed record SourceLiteral(string? Value, string File, int Line, string Method);

/// <summary>A call pattern whose argument at <see cref="ArgIndex"/> is a code literal (ARCH-9/ARCH-11, TST §6, T0.17).</summary>
internal sealed record LiteralTarget(string? Receiver, string Method, int ArgIndex);

/// <summary>The call patterns ARCH-9 and ARCH-11 look for.</summary>
internal static class LiteralTargets
{
    /// <summary>Error code arguments: the Kernel factories of <c>Error</c> (K §5.2) and <c>ErrorCode</c> (K §4.2).</summary>
    public static readonly IReadOnlyList<LiteralTarget> ErrorCodeTargets =
    [
        new("Error", "Create", 1),
        new("Error", "Validation", 0),
        new("Error", "NotFound", 0),
        new("Error", "Conflict", 0),
        new("Error", "Forbidden", 0),
        new("Error", "Unprocessable", 0),
        new("Error", "Unavailable", 0),
        new("ErrorCode", "FromTrusted", 0),
        new("ErrorCode", "Of", 0),
    ];

    /// <summary>Permission code arguments: <c>RequirePermission(…)</c> (API §6) and <c>PermissionCode.FromTrusted</c> (RGT §4).</summary>
    public static readonly IReadOnlyList<LiteralTarget> PermissionCodeTargets =
    [
        new(null, "RequirePermission", 0),
        new("PermissionCode", "FromTrusted", 0),
    ];
}

/// <summary>
/// Reads the literal (or locally resolvable <c>const string</c>) arguments of <see cref="LiteralTarget"/> calls directly
/// from a module's own <c>.cs</c> source, syntactically (no semantic model or compilation needed): ARCH-9 and ARCH-11
/// only need the literal text, and this mirrors <c>Watchpoint.Analyzers</c>' use of Roslyn (TST §7) rather than adding an
/// IL-level interpreter to this project.
/// </summary>
internal static class SourceLiterals
{
    public static IReadOnlyList<SourceLiteral> ScanLiterals(string projectDirectory, IReadOnlyList<LiteralTarget> targets)
    {
        if (!Directory.Exists(projectDirectory))
        {
            return [];
        }

        var files = SourceFiles(projectDirectory).ToList();
        var trees = files.Select(f => (File: f, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f))).ToList();
        var consts = ConstStrings(trees.Select(t => t.Tree));

        var results = new List<SourceLiteral>();
        foreach (var (file, tree) in trees)
        {
            var root = tree.GetRoot();
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var target = Match(invocation, targets);
                if (target is null)
                {
                    continue;
                }

                var args = invocation.ArgumentList.Arguments;
                var value = target.ArgIndex < args.Count ? Resolve(args[target.ArgIndex].Expression, consts) : null;
                var line = tree.GetLineSpan(invocation.Span).StartLinePosition.Line + 1;
                results.Add(new SourceLiteral(value, file, line, target.Method));
            }
        }

        return results;
    }

    private static LiteralTarget? Match(InvocationExpressionSyntax invocation, IReadOnlyList<LiteralTarget> targets)
    {
        string methodName;
        string? receiver;
        switch (invocation.Expression)
        {
            case MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } member:
                methodName = generic.Identifier.Text;
                receiver = ReceiverName(member.Expression);
                break;
            case MemberAccessExpressionSyntax member:
                methodName = member.Name.Identifier.Text;
                receiver = ReceiverName(member.Expression);
                break;
            default:
                return null;
        }

        return targets.FirstOrDefault(t => t.Method == methodName && (t.Receiver is null || t.Receiver == receiver));
    }

    private static string? ReceiverName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        _ => null,
    };

    /// <summary>Resolves a string literal, a reference to a <c>const string</c> field, or a <c>+</c> of two such, else <c>null</c>.</summary>
    private static string? Resolve(ExpressionSyntax expression, IReadOnlyDictionary<string, string> consts) => expression switch
    {
        ParenthesizedExpressionSyntax paren => Resolve(paren.Expression, consts),
        LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) => lit.Token.ValueText,
        IdentifierNameSyntax id => consts.GetValueOrDefault(id.Identifier.Text),
        MemberAccessExpressionSyntax member => consts.GetValueOrDefault(member.Name.Identifier.Text),
        BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AddExpression) =>
            Resolve(bin.Left, consts) is { } l && Resolve(bin.Right, consts) is { } r ? l + r : null,
        _ => null,
    };

    /// <summary>Every <c>const string Name = "literal";</c> field declared anywhere in the project (name collisions are not expected within one module).</summary>
    private static Dictionary<string, string> ConstStrings(IEnumerable<SyntaxTree> trees)
    {
        var consts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tree in trees)
        {
            foreach (var field in tree.GetRoot().DescendantNodes().OfType<FieldDeclarationSyntax>())
            {
                if (!field.Modifiers.Any(SyntaxKind.ConstKeyword))
                {
                    continue;
                }

                foreach (var variable in field.Declaration.Variables)
                {
                    if (variable.Initializer?.Value is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        consts[variable.Identifier.Text] = lit.Token.ValueText;
                    }
                }
            }
        }

        return consts;
    }

    private static IEnumerable<string> SourceFiles(string projectDirectory) =>
        Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));
}
