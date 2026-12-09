namespace Watchpoint.Integration.Snmp.Mib;

/// <summary>What a MIB node is.</summary>
internal enum MibNodeKind
{
    /// <summary>An <c>OBJECT IDENTIFIER</c> value, <c>MODULE-IDENTITY</c> or <c>OBJECT-IDENTITY</c>.</summary>
    Identifier,

    /// <summary>An <c>OBJECT-TYPE</c> (scalar, table, row or column).</summary>
    Object,

    /// <summary>A <c>NOTIFICATION-TYPE</c> or SMIv1 <c>TRAP-TYPE</c>.</summary>
    Notification,

    /// <summary>A group, compliance or capabilities statement (kept only for its OID).</summary>
    Conformance,
}

/// <summary>One OID component of a value: a name (<c>mib-2</c>), a number, or both (<c>org(3)</c>).</summary>
internal readonly record struct OidComponent(string? Name, long? Number);

/// <summary>A type: a base type or textual convention, with enumerations and table structure.</summary>
/// <param name="Name">The type name (<c>INTEGER</c>, <c>OCTET STRING</c>, <c>DisplayString</c>, <c>Counter32</c>, …).</param>
/// <param name="Enums">Enumerated values (named numbers of <c>INTEGER</c> or bit names of <c>BITS</c>).</param>
/// <param name="SequenceOf">For a table: the row entry type.</param>
internal sealed record MibSyntax(string Name, IReadOnlyDictionary<long, string>? Enums = null, string? SequenceOf = null)
{
    public static MibSyntax Of(string name) => new(name);
}

/// <summary>A node defined in a module.</summary>
internal sealed class MibNode
{
    public required string Name { get; init; }

    public required string Module { get; init; }

    public required MibNodeKind Kind { get; init; }

    public required IReadOnlyList<OidComponent> Value { get; init; }

    public int Line { get; init; }

    public MibSyntax? Syntax { get; init; }

    public string? Access { get; init; }

    public string? Units { get; init; }

    public IReadOnlyList<string> Index { get; init; } = [];

    public bool ImpliedLast { get; init; }

    public string? Augments { get; init; }

    public IReadOnlyList<string> Objects { get; init; } = [];

    public string? Description { get; init; }

    /// <summary>For an SMIv1 <c>TRAP-TYPE</c>: the enterprise; <see cref="Value"/> holds the specific trap number.</summary>
    public string? TrapEnterprise { get; init; }

    /// <summary>Gets or sets the resolved OID, once the repository resolved it.</summary>
    public string? Oid { get; set; }

    public string FullName => Module + "::" + Name;
}

/// <summary>A textual convention or type assignment.</summary>
internal sealed record MibTypeDefinition(string Name, MibSyntax Syntax, string? DisplayHint);

/// <summary>A problem found while parsing or resolving (a warning unless <see cref="Error"/>).</summary>
internal sealed record MibProblem(string Module, int Line, string Message, bool Error = false)
{
    public override string ToString() => $"{Module}:{Line}: {Message}";
}

/// <summary>A parsed module.</summary>
internal sealed class MibModule
{
    public required string Name { get; init; }

    /// <summary>Gets imported symbols by the module they come from.</summary>
    public Dictionary<string, string> Imports { get; } = new(StringComparer.Ordinal);

    public List<MibNode> Nodes { get; } = [];

    public Dictionary<string, MibTypeDefinition> Types { get; } = new(StringComparer.Ordinal);

    public List<MibProblem> Problems { get; } = [];

    /// <summary>Gets or sets the module text size, for limits.</summary>
    public int Size { get; init; }
}
