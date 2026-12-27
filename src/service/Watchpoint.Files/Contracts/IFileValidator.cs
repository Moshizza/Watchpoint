using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>Reads an upload of some types before it is kept (spec FIL §6.3).</summary>
public interface IFileValidator
{
    /// <summary>The media types it reads.</summary>
    IReadOnlySet<string> ContentTypes { get; }

    /// <summary>The only category whose files it reads, before the validators of every category; <see langword="null"/> for every category.</summary>
    string? Category => null;

    /// <summary>Checks an upload whose first bytes already match its type.</summary>
    /// <param name="content">The bytes, seekable, at the start.</param>
    /// <param name="file">What it is.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What to keep, or why the file is refused (<c>files.content.invalid</c>).</returns>
    ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct);
}
