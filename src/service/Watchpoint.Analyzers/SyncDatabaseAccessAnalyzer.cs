using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Watchpoint.Analyzers;

/// <summary>
/// WP0006: synchronous database access is forbidden in <c>src/</c>, because connections open asynchronously only (STO §5) and a
/// synchronous call works only while the pool has a free connection. Reported: methods of EF Core, ADO.NET and Npgsql that have an
/// <c>…Async</c> counterpart, and queries (<c>IQueryable</c>) run by LINQ operators or a <c>foreach</c>. SQLite files are exempt.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SyncDatabaseAccessAnalyzer : DiagnosticAnalyzer
{
    private static readonly string[] _databaseNamespaces = ["Microsoft.EntityFrameworkCore", "System.Data.Common", "Npgsql"];

    // They have an asynchronous counterpart but do no I/O of their own, or only release what was opened.
    private static readonly ImmutableHashSet<string> _harmless = ImmutableHashSet.Create(
        StringComparer.Ordinal, "Add", "AddRange", "CreateDbContext", "Close", "Dispose", "GetFieldValue", "IsDBNull");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rules.SyncDatabaseAccess);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (Rules.IsTestCode(start.Options))
            {
                return;
            }

            var compilation = start.Compilation;
            var queryable = compilation.GetTypeByMetadataName("System.Linq.IQueryable");
            var queryableOperators = compilation.GetTypeByMetadataName("System.Linq.Queryable");
            var enumerableOperators = compilation.GetTypeByMetadataName("System.Linq.Enumerable");
            var expression = compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");

            bool IsQuery(ITypeSymbol? type) =>
                queryable is not null && type is not null
                && (SymbolEqualityComparer.Default.Equals(type, queryable) || type.AllInterfaces.Contains(queryable, SymbolEqualityComparer.Default));

            bool RunsQuery(IInvocationOperation call)
            {
                var method = call.TargetMethod;
                var type = method.ContainingType;
                if (SymbolEqualityComparer.Default.Equals(type, queryableOperators))
                {
                    return method.Name != "AsQueryable" && !IsQuery(method.ReturnType);
                }

                return SymbolEqualityComparer.Default.Equals(type, enumerableOperators) && call.Arguments.Any(a => IsQuery(Unconverted(a.Value).Type));
            }

            start.RegisterOperationAction(
                op =>
                {
                    var call = (IInvocationOperation)op.Operation;
                    if ((RunsQuery(call) || IsSyncDatabaseMethod(call, op.ContainingSymbol)) && !InExpressionTree(call, expression))
                    {
                        op.ReportDiagnostic(Diagnostic.Create(Rules.SyncDatabaseAccess, call.Syntax.GetLocation(), call.TargetMethod.Name));
                    }
                },
                OperationKind.Invocation);

            start.RegisterOperationAction(
                op =>
                {
                    if (op.Operation is IForEachLoopOperation { IsAsynchronous: false } loop && IsQuery(Unconverted(loop.Collection).Type))
                    {
                        op.ReportDiagnostic(Diagnostic.Create(Rules.SyncDatabaseAccess, loop.Collection.Syntax.GetLocation(), "foreach"));
                    }
                },
                OperationKind.Loop);
        });
    }

    private static bool IsSyncDatabaseMethod(IInvocationOperation call, ISymbol caller)
    {
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        while (method.OverriddenMethod is { } overridden)
        {
            method = overridden;
        }

        if (_harmless.Contains(method.Name) || !IsIn(method.ContainingType, _databaseNamespaces) || IsIn(call.Instance?.Type, ["Microsoft.Data.Sqlite"]))
        {
            return false;
        }

        // An override that calls its base implementation adds to a method whose callers are checked.
        if (call.Instance is IInstanceReferenceOperation && caller is IMethodSymbol { OverriddenMethod: not null } && caller.Name == method.Name)
        {
            return false;
        }

        for (var type = method.ContainingType; type is not null; type = type.BaseType)
        {
            if (!type.GetMembers(method.Name + "Async").IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIn(ITypeSymbol? type, string[] namespaces)
    {
        var name = type?.ContainingNamespace?.ToDisplayString();
        return name is not null && namespaces.Any(n => name == n || name.StartsWith(n + ".", StringComparison.Ordinal));
    }

    private static IOperation Unconverted(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    // A call inside a lambda compiled to an expression tree is translated to SQL as a part of the query around it.
    private static bool InExpressionTree(IOperation operation, INamedTypeSymbol? expression)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IConversionOperation or IDelegateCreationOperation
                && expression is not null && SymbolEqualityComparer.Default.Equals(current.Type?.OriginalDefinition, expression))
            {
                return true;
            }
        }

        return false;
    }
}
