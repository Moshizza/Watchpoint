namespace Watchpoint.Files.Contracts;

/// <summary>What a scanner said about a file.</summary>
public enum ScanVerdict
{
    /// <summary>Nothing found.</summary>
    Clean,

    /// <summary>A threat was found.</summary>
    Infected,

    /// <summary>The scanner could not tell.</summary>
    Error,
}

/// <summary>A verdict with the name of the threat, or what went wrong.</summary>
/// <param name="Verdict">The verdict.</param>
/// <param name="Detail">The threat or the error; <see langword="null"/> when clean.</param>
public sealed record ScanResult(ScanVerdict Verdict, string? Detail = null);
