using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// The texts that reach an argument anywhere in the source of the service: through constants, variables, the arms of a choice, what a
/// method returns, the members of a record, and the parameters of the methods in between. What it cannot follow it says.
/// </summary>
internal sealed class SourceValues
{
    // What the projects import by themselves (ImplicitUsings); the files that the build writes for it are not read.
    private const string Usings = """
        global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http;
        global using System.Threading; global using System.Threading.Tasks; global using System.Net.Http.Json; global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting; global using Microsoft.AspNetCore.Http; global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration; global using Microsoft.Extensions.DependencyInjection; global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private readonly CSharpCompilation _all;
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];
    private readonly Dictionary<ExpressionSyntax, ISymbol[]> _called = [];
    private readonly HashSet<SyntaxNode> _joining = [];
    private IReadOnlyCollection<string> _ends = [];
    private readonly ILookup<string, InvocationExpressionSyntax> _calls;
    private readonly ILookup<string, ExpressionSyntax> _creations;
    private readonly ILookup<string, AssignmentExpressionSyntax> _set;

    public SourceValues(IEnumerable<string> files)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        SyntaxTree[] trees = [CSharpSyntaxTree.ParseText(Usings, options), .. files.AsParallel().AsOrdered().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f))];
        var projects = trees.Select(t => t.FilePath).Where(f => f.Length > 0).SelectMany(f => f.Split(Path.DirectorySeparatorChar)).ToHashSet(StringComparer.Ordinal);
        var libraries = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => !projects.Contains(Path.GetFileNameWithoutExtension(f))).Select(f => MetadataReference.CreateFromFile(f));
        _all = CSharpCompilation.Create("service", trees, libraries, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var nodes = trees.AsParallel().SelectMany(t => t.GetRoot().DescendantNodes()
            .Where(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or AssignmentExpressionSyntax)).ToList();
        _calls = nodes.OfType<InvocationExpressionSyntax>().ToLookup(i => NameOf(i.Expression), StringComparer.Ordinal);
        _creations = nodes.OfType<BaseObjectCreationExpressionSyntax>().ToLookup(c => c is ObjectCreationExpressionSyntax o ? NameOf(o.Type) : string.Empty, c => (ExpressionSyntax)c, StringComparer.Ordinal);
        _set = nodes.OfType<AssignmentExpressionSyntax>().ToLookup(a => NameOf(a.Left), StringComparer.Ordinal);
    }

    /// <summary>A text and where it stands; the text is null where the source could not be followed.</summary>
    public readonly record struct Found(string? Text, string Where)
    {
        /// <summary>The file and the expression, without the line, which changes with every edit above it.</summary>
        public string Place => Where.IndexOf(':', StringComparison.Ordinal) is var file ? Where[..file] + Where[Where.IndexOf(' ', file)..] : Where;
    }

    /// <summary>
    /// What reaches the parameter of this name of any method of a type, constructors included. At the places in <paramref name="ends"/> (<see cref="Found.Place"/>) it goes
    /// no further and says that it did not.
    /// </summary>
    public IReadOnlyList<Found> Of(string type, string parameter, params IReadOnlyCollection<string> ends)
    {
        _ends = ends;
        var owner = _all.GetTypeByMetadataName(type) ?? throw new InvalidOperationException($"{type} is not in the source.");
        var seen = new HashSet<object>();
        var parameters = owner.GetMembers().OfType<IMethodSymbol>().SelectMany(m => m.Parameters).Where(p => p.Name == parameter).ToList();
        return parameters.Count == 0
            ? throw new InvalidOperationException($"No method of {type} has a parameter {parameter}.")
            : [.. parameters.SelectMany(p => Passed(p, seen)).Distinct()];
    }

    /// <summary>The names of the members of an enumeration.</summary>
    public IReadOnlyList<string> Members(string type) =>
        [.. (_all.GetTypeByMetadataName(type) ?? throw new InvalidOperationException($"{type} is not in the source.")).GetMembers().OfType<IFieldSymbol>().Select(f => f.Name)];

    /// <summary>The constant texts of the classes whose name ends in one of these words.</summary>
    public IReadOnlyList<string> Constants(params string[] endings) =>
    [
        .. _all.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(c => endings.Any(e => c.Identifier.Text.EndsWith(e, StringComparison.Ordinal)))
            .Select(c => ModelOf(c).GetDeclaredSymbol(c)!).SelectMany(c => c.GetMembers()).OfType<IFieldSymbol>()
            .Select(f => f.ConstantValue).OfType<string>().Distinct(),
    ];

    private IEnumerable<Found> Values(ExpressionSyntax expression, HashSet<object> seen)
    {
        // A value that depends on itself (a loop, a method that calls itself) adds nothing new.
        if (!seen.Add(expression))
        {
            return [];
        }

        if (_ends.Count > 0 && new Found(null, Where(expression)) is var end && _ends.Contains(end.Place))
        {
            return [end];
        }

        var model = ModelOf(expression);
        if (model.GetConstantValue(expression) is { HasValue: true } constant)
        {
            return constant.Value is string text ? [new(text, Where(expression))] : [];
        }

        return expression switch
        {
            ThrowExpressionSyntax => [],
            ParenthesizedExpressionSyntax p => Values(p.Expression, seen),
            PostfixUnaryExpressionSyntax p => Values(p.Operand, seen),
            CastExpressionSyntax c => Values(c.Expression, seen),
            AwaitExpressionSyntax a => Values(a.Expression, seen),
            ConditionalAccessExpressionSyntax c => Values(c.WhenNotNull, seen),
            ConditionalExpressionSyntax { Condition: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Contains" } asked } test } c => Chosen(c, asked.Expression, test, seen),
            ConditionalExpressionSyntax c => [.. Values(c.WhenTrue, seen), .. Values(c.WhenFalse, seen)],
            SwitchExpressionSyntax s => [.. s.Arms.SelectMany(a => Values(a.Expression, seen))],
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression) => [.. Values(b.Left, seen), .. Values(b.Right, seen)],
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression) => Joined([b.Left, b.Right], b),
            InterpolatedStringExpressionSyntax i => Joined(i.Contents, i),
            BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var only] } => Values(only.Expression, seen),
            InvocationExpressionSyntax i => Returned(i, model, seen),
            _ => OfSymbol(model.GetSymbolInfo(expression).Symbol, expression, seen),
        };
    }

    /// <summary>A choice by what a text contains: only the arms that one of its texts can take.</summary>
    private IEnumerable<Found> Chosen(ConditionalExpressionSyntax choice, ExpressionSyntax asked, InvocationExpressionSyntax test, HashSet<object> seen)
    {
        var part = ModelOf(test).GetConstantValue(test.ArgumentList.Arguments[0].Expression).Value?.ToString();
        var texts = Values(asked, []).Select(v => v.Text).ToList();
        return
        [
            .. part is null || texts.Exists(t => t?.Contains(part, StringComparison.Ordinal) != false) ? Values(choice.WhenTrue, seen) : [],
            .. part is null || texts.Exists(t => t?.Contains(part, StringComparison.Ordinal) != true) ? Values(choice.WhenFalse, seen) : [],
        ];
    }

    /// <summary>Each text of a part with each text of the next. The parts are followed anew: also what was seen elsewhere belongs to these texts.</summary>
    private IEnumerable<Found> Joined(IEnumerable<SyntaxNode> parts, SyntaxNode whole)
    {
        if (!_joining.Add(whole))
        {
            return [];
        }

        IEnumerable<string?> texts = [string.Empty];
        foreach (var part in parts)
        {
            List<string?> next = part switch
            {
                InterpolatedStringTextSyntax t => [t.TextToken.ValueText],
                InterpolationSyntax i => [.. Values(i.Expression, []).Select(v => v.Text).Distinct()],
                _ => [.. Values((ExpressionSyntax)part, []).Select(v => v.Text).Distinct()],
            };
            texts = [.. texts.SelectMany(t => next.Select(n => t is null || n is null ? null : t + n)).Distinct()];
        }

        _joining.Remove(whole);
        return [.. texts.Select(t => new Found(t, Where(whole)))];
    }

    private IEnumerable<Found> OfSymbol(ISymbol? symbol, ExpressionSyntax at, HashSet<object> seen)
    {
        switch (symbol)
        {
            case IParameterSymbol parameter:
                return Passed(parameter, seen);
            case ILocalSymbol local when local.DeclaringSyntaxReferences is [var declared]:
                return Assigned(local, declared.GetSyntax(), at, seen);

            // The text of an id, e.g. ErrorCode.Value.
            case IPropertySymbol { Name: "Value" } when at is MemberAccessExpressionSyntax member:
                return Values(member.Expression, seen);
            case IFieldSymbol { Name: "Empty", ContainingType.SpecialType: SpecialType.System_String }:
                return [];
            case IPropertySymbol or IFieldSymbol when symbol.DeclaringSyntaxReferences.Length > 0:
                return Member(symbol, at, seen);
            default:
                return [new(null, Where(at))];
        }
    }

    /// <summary>What a variable of a method is set to. Not followed: a loop, a part of a pattern, an out argument.</summary>
    private IEnumerable<Found> Assigned(ILocalSymbol local, SyntaxNode declared, ExpressionSyntax at, HashSet<object> seen)
    {
        List<ExpressionSyntax> values = [.. _set[local.Name].Where(a => SymbolEqualityComparer.Default.Equals(SymbolOf(a.Left), local)).Select(a => a.Right)];
        if (declared is VariableDeclaratorSyntax { Initializer.Value: { } first })
        {
            values.Add(first);
        }
        else if (declared is SingleVariableDesignationSyntax { Parent: RecursivePatternSyntax { PropertyPatternClause.Subpatterns.Count: 0, Parent: IsPatternExpressionSyntax whole } })
        {
            // x is { } name
            values.Add(whole.Expression);
        }
        else if (declared is SingleVariableDesignationSyntax { Parent: ParenthesizedVariableDesignationSyntax { Parent: DeclarationExpressionSyntax { Parent: AssignmentExpressionSyntax parts } } names })
        {
            // var (name, other) = …
            var index = names.Variables.IndexOf((VariableDesignationSyntax)declared);
            var tuples = Parts(parts.Right).ToList();
            if (tuples.Exists(t => t is null))
            {
                return [new(null, Where(at))];
            }

            values.AddRange(tuples.Select(t => t!.Arguments[index].Expression));
        }
        else if (declared is ForEachStatementSyntax loop && Elements(loop.Expression) is { } elements)
        {
            values.AddRange(elements);
        }
        else if (declared is not VariableDeclaratorSyntax)
        {
            return [new(null, Where(at))];
        }

        return [.. values.SelectMany(v => Values(v, seen))];
    }

    private static IEnumerable<ExpressionSyntax>? Elements(ExpressionSyntax list) => list switch
    {
        ImplicitArrayCreationExpressionSyntax a => a.Initializer.Expressions,
        ArrayCreationExpressionSyntax { Initializer: { } i } => i.Expressions,
        CollectionExpressionSyntax c when c.Elements.All(e => e is ExpressionElementSyntax) => c.Elements.Cast<ExpressionElementSyntax>().Select(e => e.Expression),
        _ => null,
    };

    private static IEnumerable<TupleExpressionSyntax?> Parts(ExpressionSyntax value) => value switch
    {
        ConditionalExpressionSyntax c => [.. Parts(c.WhenTrue), .. Parts(c.WhenFalse)],
        SwitchExpressionSyntax s => s.Arms.Where(a => a.Expression is not ThrowExpressionSyntax).SelectMany(a => Parts(a.Expression)),
        _ => [value as TupleExpressionSyntax],
    };

    /// <summary>What a field or property is set to, where it is declared and elsewhere; the one of a record also by its constructor.</summary>
    private IEnumerable<Found> Member(ISymbol member, ExpressionSyntax at, HashSet<object> seen)
    {
        if (!seen.Add(member))
        {
            return [];
        }

        var declared = member.DeclaringSyntaxReferences[0].GetSyntax();
        if (declared is ParameterSyntax parameter && ModelOf(declared).GetDeclaredSymbol(parameter) is { } given)
        {
            return [.. Passed(given, seen), .. SetElsewhere().ToList().SelectMany(v => Values(v, seen))];
        }

        var value = declared switch
        {
            VariableDeclaratorSyntax v => v.Initializer?.Value,
            PropertyDeclarationSyntax p => p.Initializer?.Value ?? p.ExpressionBody?.Expression,
            _ => null,
        };
        var elsewhere = SetElsewhere().ToList();
        return value is null && elsewhere.Count == 0 ? [new(null, Where(at))] : [.. value is null ? [] : Values(value, seen), .. elsewhere.SelectMany(v => Values(v, seen))];

        IEnumerable<ExpressionSyntax> SetElsewhere() =>
            _set[member.Name].Where(a => SymbolEqualityComparer.Default.Equals(SymbolOf(a.Left)?.OriginalDefinition, member.OriginalDefinition)).Select(a => a.Right);
    }

    /// <summary>What the callers give for a parameter.</summary>
    private List<Found> Passed(IParameterSymbol parameter, HashSet<object> seen)
    {
        if (!seen.Add(parameter.OriginalDefinition) || parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return [];
        }

        var calls = method.MethodKind is MethodKind.Constructor
            ? _creations[method.ContainingType.Name].Concat(_creations[string.Empty])
            : method.MethodKind is MethodKind.LambdaMethod or MethodKind.DelegateInvoke ? [] : _calls[method.Name];
        var found = new List<Found>();
        foreach (var call in calls.Where(c => IsCallOf(c, method)))
        {
            var arguments = call is InvocationExpressionSyntax i ? i.ArgumentList : ((BaseObjectCreationExpressionSyntax)call).ArgumentList;
            var index = parameter.Ordinal - (method.IsExtensionMethod && SymbolOf(call) is IMethodSymbol { ReducedFrom: not null } ? 1 : 0);
            var value = arguments?.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == parameter.Name)
                ?? (index >= 0 && arguments?.Arguments.Count > index && arguments.Arguments[index].NameColon is null ? arguments.Arguments[index] : null);
            if (value is not null)
            {
                found.AddRange(Values(value.Expression, seen));
            }
            else if (parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is string text)
            {
                found.Add(new Found(text, Where(call)));
            }
        }

        return found;
    }

    private bool IsCallOf(ExpressionSyntax call, IMethodSymbol method)
    {
        // By their number first: to bind a call takes time, and a "new(…)" can be one of any type.
        var given = (call as InvocationExpressionSyntax)?.ArgumentList.Arguments.Count ?? ((BaseObjectCreationExpressionSyntax)call).ArgumentList?.Arguments.Count ?? 0;
        if (given > method.Parameters.Length && !method.Parameters.Any(p => p.IsParams) || given < method.Parameters.Count(p => !p.IsOptional && !p.IsParams) - (method.IsExtensionMethod ? 1 : 0))
        {
            return false;
        }

        if (!_called.TryGetValue(call, out var called))
        {
            var info = ModelOf(call).GetSymbolInfo(call);
            _called[call] = called = [.. new[] { info.Symbol }.Concat(info.CandidateSymbols).OfType<IMethodSymbol>().Select(m => (m.ReducedFrom ?? m).OriginalDefinition)];
        }

        return called.OfType<IMethodSymbol>().Any(m => SymbolEqualityComparer.Default.Equals(m, method.OriginalDefinition) || Implements(method, m));
    }

    /// <summary>Whether a method is the one behind a call of its interface or base class.</summary>
    private static bool Implements(IMethodSymbol method, IMethodSymbol called) =>
        called.ContainingType.TypeKind == TypeKind.Interface
            ? SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(called), method)
            : called.IsAbstract && SymbolEqualityComparer.Default.Equals(method.OverriddenMethod?.OriginalDefinition, called);

    private IEnumerable<Found> Returned(InvocationExpressionSyntax call, SemanticModel model, HashSet<object> seen)
    {
        // What the build generates is not read; a call with such an argument has its method as a candidate only.
        var info = model.GetSymbolInfo(call);
        if ((info.Symbol ?? (info.CandidateSymbols is [var only] ? only : null)) is not IMethodSymbol method)
        {
            return [new(null, Where(call))];
        }

        // An id made of a text, e.g. ErrorCode.Of("…").
        if (method is { IsStatic: true, Parameters.Length: 1 } && SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ContainingType))
        {
            return Values(call.ArgumentList.Arguments[0].Expression, seen);
        }

        var values = method.OriginalDefinition.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).SelectMany(Returns).ToList();
        return values.Count == 0 ? [new(null, Where(call))] : [.. values.SelectMany(v => Values(v, seen))];
    }

    private static IEnumerable<ExpressionSyntax> Returns(SyntaxNode method) =>
        (method as MethodDeclarationSyntax)?.ExpressionBody is { } body ? [body.Expression]
        : (method as LocalFunctionStatementSyntax)?.ExpressionBody is { } local ? [local.Expression]
        : method.DescendantNodes(n => n == method || n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)).OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>();

    private ISymbol? SymbolOf(ExpressionSyntax expression) => ModelOf(expression).GetSymbolInfo(expression).Symbol;

    private SemanticModel ModelOf(SyntaxNode node) => _models.TryGetValue(node.SyntaxTree, out var known) ? known : _models[node.SyntaxTree] = _all.GetSemanticModel(node.SyntaxTree);

    private static string NameOf(SyntaxNode node) => node switch
    {
        SimpleNameSyntax n => n.Identifier.Text,
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        MemberBindingExpressionSyntax b => b.Name.Identifier.Text,
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        _ => string.Empty,
    };

    private static string Where(SyntaxNode node)
    {
        var at = node.GetLocation().GetLineSpan();
        return $"{Path.GetFileName(at.Path)}:{at.StartLinePosition.Line + 1} {node.ToString().Split('\n')[0]}";
    }
}
