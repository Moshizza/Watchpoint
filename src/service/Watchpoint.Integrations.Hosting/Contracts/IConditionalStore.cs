namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// A node-side connection store that changes a value only while it is still one the writer knows. A remote host that wrote while no
/// node was there gives its value later (IHO §10): meanwhile the connection can have run elsewhere, and what was stored there stays.
/// </summary>
public interface IConditionalStore
{
    /// <summary>Replaces a value if the stored one is known to the writer: compared and written in one step in the database.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The new value, or <see langword="null"/> to delete the entry.</param>
    /// <param name="known">The SHA-256 of each value the writer knows; an empty one stands for "no entry".</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether the store has the new value now.</returns>
    ValueTask<bool> ReplaceAsync(string key, ReadOnlyMemory<byte>? value, IReadOnlyCollection<byte[]> known, CancellationToken ct);
}
