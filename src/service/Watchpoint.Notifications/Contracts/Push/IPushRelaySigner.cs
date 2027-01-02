using Watchpoint.Kernel.Results;

namespace Watchpoint.Notifications.Contracts.Push;

/// <summary>Signs the requests to the push relay with the key of the installation (spec PSH §3.2; LIC has the key, the host connects it).</summary>
public interface IPushRelaySigner
{
    /// <summary>Signs one request.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path, without a query.</param>
    /// <param name="site">The site as the relay knows it; <see langword="null"/> while it registers: the installation signs.</param>
    /// <param name="body">The body.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The headers of the request.</returns>
    Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? site, ReadOnlyMemory<byte> body, CancellationToken ct);
}
