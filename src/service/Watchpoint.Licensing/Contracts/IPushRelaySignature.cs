using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Contracts;

/// <summary>Signs requests to the push relay with the key of the installation (spec PSH §3.2). It signs nothing else.</summary>
public interface IPushRelaySignature
{
    /// <summary>Signs one request, with the time of now.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path, without a query.</param>
    /// <param name="site">The site as the relay knows it; <see langword="null"/>: the installation itself, which registers.</param>
    /// <param name="body">The body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The headers of the request.</returns>
    Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? site, ReadOnlyMemory<byte> body, CancellationToken ct);
}
