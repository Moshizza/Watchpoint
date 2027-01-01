using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Watchpoint.Analyzers;

/// <summary>
/// WP0007: a time in an argument of an error or a message is a <c>DateTimeOffset</c> (spec K §5.4). Made into text by the module,
/// its form would depend on the module, and the reader could not be shown their own language and time zone.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TimeAsTextAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> _messages = ImmutableHashSet.Create(
        "Watchpoint.Kernel.Results.Error", "Watchpoint.Kernel.Results.FieldError", "Watchpoint.Kernel.Text.Message",
        "Watchpoint.Integration.Abstractions.Model.ConnectorMessage");

    private static readonly ImmutableHashSet<string> _times = ImmutableHashSet.Create(
        "System.DateTimeOffset", "System.DateTime", "NodaTime.Instant", "NodaTime.ZonedDateTime", "NodaTime.OffsetDateTime");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rules.TimeAsText);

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

            start.RegisterOperationAction(
                op =>
                {
                    var call = (IInvocationOperation)op.Operation;
                    if (TimeOf(call) is { } time && InMessage(call))
                    {
                        op.ReportDiagnostic(Diagnostic.Create(Rules.TimeAsText, call.Syntax.GetLocation(), time.Name));
                    }
                },
                OperationKind.Invocation);

            start.RegisterOperationAction(
                op =>
                {
                    var hole = (IInterpolationOperation)op.Operation;
                    if (IsTime(hole.Expression.Type) is { } time && InMessage(hole))
                    {
                        op.ReportDiagnostic(Diagnostic.Create(Rules.TimeAsText, hole.Syntax.GetLocation(), time.Name));
                    }
                },
                OperationKind.Interpolation);
        });
    }

    /// <summary>The type of the time that a call makes into text: <c>time.ToString(…)</c>, also of a time that may be missing.</summary>
    private static ITypeSymbol? TimeOf(IInvocationOperation call) =>
        call.TargetMethod.Name.StartsWith("To", System.StringComparison.Ordinal) && call.Type?.SpecialType == SpecialType.System_String
            ? IsTime(call.Instance?.Type)
            : null;

    private static ITypeSymbol? IsTime(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        return type is not null && _times.Contains(type.ToDisplayString()) ? type : null;
    }

    /// <summary>Whether the value goes into the arguments of an error or a message: a call or constructor that makes one is around it.</summary>
    private static bool InMessage(IOperation operation)
    {
        for (var around = operation.Parent; around is not null; around = around.Parent)
        {
            switch (around)
            {
                case IAnonymousFunctionOperation or ILocalFunctionOperation:
                    return false;
                case IArgumentOperation { Parameter.Name: "developerDetail" }:
                case IMemberInitializerOperation or ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.Name: "DeveloperDetail" } }:
                    // For the log, not for the reader.
                    return false;
                case IInvocationOperation or IObjectCreationOperation when Makes(around.Type):
                    return true;
            }
        }

        return false;
    }

    private static bool Makes(ITypeSymbol? type) => type is not null && _messages.Contains(type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString());
}
