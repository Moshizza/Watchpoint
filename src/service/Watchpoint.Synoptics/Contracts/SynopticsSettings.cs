namespace Watchpoint.Synoptics.Contracts;

/// <summary>The settings of synoptics (spec SYN §13), section <c>Synoptics</c>.</summary>
public sealed record SynopticsSettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Synoptics";

    /// <summary>Gets the addresses web widgets and links may point to: <c>http(s)://host[:port][/path]</c>.</summary>
    public IReadOnlyList<string> AllowedUrls { get; init; } = [];

    /// <summary>Gets the most elements of a document.</summary>
    public int MaxElements { get; init; } = 20_000;

    /// <summary>Gets the most bytes of a document (below the body limit of the API).</summary>
    public int MaxDocumentBytes { get; init; } = 8 * 1024 * 1024;
}
