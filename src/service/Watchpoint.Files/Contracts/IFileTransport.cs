using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Contracts;

/// <summary>
/// Carries content between the nodes of a cluster (spec FIL §8, CLU §10). It keeps nothing: every node has its own copy in its file directory, and what is on
/// the way can be lost at any time and is sent again. Without one the node is alone and copies nothing.
/// </summary>
public interface IFileTransport
{
    /// <summary>Raised when another node says that there is something to send or to fetch. It can get lost: look from time to time as well.</summary>
    event Action? News;

    /// <summary>Gets the nodes that run and keep files, this one included.</summary>
    IReadOnlySet<NodeId> Nodes { get; }

    /// <summary>
    /// Gets all nodes of the cluster, also those that do not run now, without the removed ones; without this node as long as that is not known.
    /// </summary>
    IReadOnlySet<NodeId> Members { get; }

    /// <summary>What is on the way now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The content, or <see langword="null"/> while the nodes cannot reach each other.</returns>
    ValueTask<FilesUnderway?> ListAsync(CancellationToken ct);

    /// <summary>Puts content on the way; the bytes are not checked here.</summary>
    /// <param name="sha256">The content hash.</param>
    /// <param name="content">The bytes, read to the end.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask SendAsync(string sha256, Stream content, CancellationToken ct);

    /// <summary>Reads content that is on the way. Reading throws <see cref="InvalidDataException"/> when a part of it is missing or damaged.</summary>
    /// <param name="sha256">The content hash.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bytes, which the reader verifies, or <see langword="null"/>.</returns>
    ValueTask<Stream?> OpenAsync(string sha256, CancellationToken ct);

    /// <summary>Takes content off the way; nothing happens when it is not there.</summary>
    /// <param name="sha256">The content hash.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask RemoveAsync(string sha256, CancellationToken ct);

    /// <summary>Raises <see cref="News"/> on the other nodes.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask NotifyAsync(CancellationToken ct);
}

/// <summary>What is on the way between the nodes.</summary>
/// <param name="Capacity">The most bytes that can be on the way at once.</param>
/// <param name="Used">The bytes taken now, also by what is half sent.</param>
/// <param name="Hashes">The name each content was sent with: its hash, and for a piece of it a point and a number.</param>
public sealed record FilesUnderway(long Capacity, long Used, IReadOnlySet<string> Hashes);
