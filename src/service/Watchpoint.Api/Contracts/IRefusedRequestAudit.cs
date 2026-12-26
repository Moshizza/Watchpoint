namespace Watchpoint.Api.Contracts;

/// <summary>
/// Hook (implemented by AUD): records that a web, mobile or API client with the right to configure tried to change the
/// configuration (spec API §5.3). Without it the request is refused all the same.
/// </summary>
public interface IRefusedRequestAudit
{
    /// <summary>Records a refused change.</summary>
    /// <param name="user">Who asked, with the client it came from.</param>
    /// <param name="method">The HTTP method.</param>
    /// <param name="route">The route of the endpoint, as a pattern (no ids).</param>
    /// <param name="remoteAddress">The address of the client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the record is taken.</returns>
    ValueTask ConfigurationRefusedAsync(ICurrentUser user, string method, string route, string? remoteAddress, CancellationToken ct);
}
