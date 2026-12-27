using System.Collections.Immutable;

namespace Watchpoint.Expressions.Internal;

/// <summary>
/// Which properties and capabilities of the device are known to be there because of <c>has(...)</c> (spec EXP §4.5). An unknown condition (§4.3) can be neither true nor false, so the question is
/// what holds while a condition is <b>not</b> false, or not true.
/// </summary>
internal static class Guards
{
    /// <summary>Nothing.</summary>
    public static readonly ImmutableHashSet<string> None = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    /// <summary>The properties (<c>cap.prop</c>) and capabilities (<c>cap</c>) that are there while a condition is not <paramref name="excluded"/>.</summary>
    /// <param name="condition">The condition.</param>
    /// <param name="excluded">The value it does not have.</param>
    /// <returns>The properties and capabilities.</returns>
    public static ImmutableHashSet<string> Unless(AstNode condition, bool excluded) => condition switch
    {
        CallNode { Method: null, Target: IdentifierNode { Name: "has" }, Arguments: [MemberAccessNode { Target: MemberAccessNode { Target: IdentifierNode { Name: "device" } } capability } property] }
            when !excluded => None.Add(capability.Member + "." + property.Member),
        CallNode { Method: null, Target: IdentifierNode { Name: "has" }, Arguments: [MemberAccessNode { Target: IdentifierNode { Name: "device" } } capability] }
            when !excluded => None.Add(capability.Member),
        UnaryNode { Operator: "!" } not => Unless(not.Operand, !excluded),

        // While `a && b` is not false neither side is; while it is not true one of them is not, and nobody knows which.
        BinaryNode { Operator: "&&" } both => excluded ? Either(both, excluded) : Both(both, excluded),
        BinaryNode { Operator: "||" } either => excluded ? Both(either, excluded) : Either(either, excluded),
        _ => None,
    };

    private static ImmutableHashSet<string> Both(BinaryNode node, bool excluded) => Unless(node.Left, excluded).Union(Unless(node.Right, excluded));

    private static ImmutableHashSet<string> Either(BinaryNode node, bool excluded) => Unless(node.Left, excluded).Intersect(Unless(node.Right, excluded));
}
