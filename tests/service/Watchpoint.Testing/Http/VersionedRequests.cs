using System.Globalization;
using System.Net.Http.Json;

namespace Watchpoint.Testing.Http;

/// <summary>Requests that carry the version of what they change (<c>If-Match</c>, API §5.4).</summary>
public static class VersionedRequests
{
    /// <summary>Sends a <c>PUT</c> of a JSON body.</summary>
    /// <param name="client">The client.</param>
    /// <param name="path">The path.</param>
    /// <param name="version">The version the change is based on; 0 for something that has none yet (the grants of a new user).</param>
    /// <param name="body">The body.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer.</returns>
    public static async Task<HttpResponseMessage> PutVersionedAsync(this HttpClient client, string path, long version, object body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"");
        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }
}
