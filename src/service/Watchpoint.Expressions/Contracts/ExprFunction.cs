namespace Watchpoint.Expressions.Contracts;

/// <summary>A function an <see cref="ExpressionEnvironment"/> adds to the standard ones.</summary>
/// <param name="ArgumentCount">The number of arguments.</param>
/// <param name="Result">The type of the result.</param>
public sealed record ExprFunction(int ArgumentCount, ExprType Result);
