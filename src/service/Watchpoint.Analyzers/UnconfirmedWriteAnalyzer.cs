using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Watchpoint.Analyzers;

/// <summary>
/// WP0008: with two database servers the driver reports a commit as a success although the wait for the second server was given up (STO §7.7). Reported in
/// <c>src/service</c>: <c>CommitAsync</c> of a database transaction, a command or a batch of Npgsql that writes, and a connection that is opened without the
/// watch. The transactions and commands of EF Core are watched by themselves.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnconfirmedWriteAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rules.UnconfirmedWrite);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            // The portal is a program of its own with one database.
            if (Rules.IsTestCode(start.Options) || start.Compilation.AssemblyName?.StartsWith("Watchpoint.Portal", System.StringComparison.Ordinal) == true)
            {
                return;
            }

            start.RegisterOperationAction(
                op =>
                {
                    var call = (IInvocationOperation)op.Operation;
                    var use = Instead(call);
                    if (use is not null)
                    {
                        op.ReportDiagnostic(Diagnostic.Create(Rules.UnconfirmedWrite, call.Syntax.GetLocation(), call.TargetMethod.Name, use));
                    }
                },
                OperationKind.Invocation);
        });
    }

    private static string? Instead(IInvocationOperation call)
    {
        if (call.Instance?.Type is not { } type)
        {
            return null;
        }

        return call.TargetMethod.Name switch
        {
            "CommitAsync" when Is(type, "System.Data.Common", "DbTransaction") && !Is(type, "Microsoft.Data.Sqlite", "SqliteTransaction") => "CommitConfirmedAsync",
            "ExecuteNonQueryAsync" when Is(type, "Npgsql", "NpgsqlCommand") || Is(type, "Npgsql", "NpgsqlBatch") => "ExecuteConfirmedAsync",
            "OpenConnectionAsync" when Is(type, "Npgsql", "NpgsqlDataSource") => "OpenAsync",
            _ => null,
        };
    }

    private static bool Is(ITypeSymbol type, string @namespace, string name)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (t.Name == name && t.ContainingNamespace?.ToDisplayString() == @namespace)
            {
                return true;
            }
        }

        return false;
    }
}
