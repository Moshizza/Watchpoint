namespace Watchpoint.Files.Contracts;

/// <summary>A part of a file.</summary>
/// <param name="Offset">The first byte.</param>
/// <param name="Length">How many bytes; <see langword="null"/> to the end.</param>
public sealed record ByteRange(long Offset, long? Length = null);
