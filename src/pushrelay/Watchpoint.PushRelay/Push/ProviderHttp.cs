namespace Watchpoint.PushRelay.Push;

/// <summary>Connections to the providers. Nothing on the way writes an address into a log: at Apple it has the token of the phone.</summary>
internal static class ProviderHttp
{
    public static HttpClient Create(string? address) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(30),
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
    })
    {
        BaseAddress = address is null ? null : new Uri(address),
        Timeout = Timeout.InfiniteTimeSpan, // The caller has one for each message.
    };
}
