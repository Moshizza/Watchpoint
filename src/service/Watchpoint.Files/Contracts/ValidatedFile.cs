namespace Watchpoint.Files.Contracts;

/// <summary>The result of a validator.</summary>
/// <param name="Replacement">The bytes to store instead of the upload (a sanitised SVG), or <see langword="null"/>.</param>
/// <param name="Metadata">Entries added to the file's metadata, e.g. <c>width</c> and <c>height</c>.</param>
public sealed record ValidatedFile(Stream? Replacement, IReadOnlyDictionary<string, string> Metadata);
