using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// The requests of scripts (SCR §7 <c>http</c>, §9). The node sends them, only to the entries of the script, and adds the secrets, which the script
/// never sees: not in an answer and not in an error.
/// </summary>
internal sealed class HttpArea(IScriptStore store, IScriptHttpTargets targets, TimeProvider time, ILogger<HttpArea> logger, ISecretVault? vault = null) : IScriptApiArea
{
    /// <summary>The requests a script may make in a minute.</summary>
    public const int PerMinute = 60;

    /// <summary>The requests of a script that may be under way at once.</summary>
    public const int AtOnce = 10;

    /// <summary>The most bytes of a request or an answer: what one call carries (SCR §5).</summary>
    public const int MaxBytes = 1024 * 1024;

    private const int DefaultSeconds = 30;

    private readonly CallRates _rates = new(time, PerMinute / 60.0, PerMinute);

    public IReadOnlyList<ScriptApiMethod> Methods => [new("http.fetch", FetchAsync)];

    private async Task<Result<string>> FetchAsync(ScriptCall call, CancellationToken ct)
    {
        if (!_rates.Begin(call.Call.ScriptId, 1, AtOnce).TryGetValue(out var running, out _))
        {
            return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitHttp, ("max", PerMinute), ("pending", AtOnce));
        }

        using (running)
        {
            var init = call.Argument(1) ?? default;
            var method = ScriptReader.Text(init, "method") ?? "GET";
            if (await FindAsync(call.Call.HttpEndpoints, call.Arguments[0].GetString()!, ct).ConfigureAwait(false) is not var (endpoint, url))
            {
                return Error.Forbidden(ScriptErrors.HttpEndpointNotAllowed);
            }

            if (!endpoint.Methods.Contains(method))
            {
                return Error.Create(ErrorKind.Forbidden, ScriptErrors.HttpMethodNotAllowed, ("method", method));
            }

            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            if (Fill(request, init, endpoint) is { } refused)
            {
                return refused;
            }

            var seconds = init.ValueKind == JsonValueKind.Object && init.TryGetProperty("timeoutSeconds", out var given) ? given.GetInt32() : DefaultSeconds;
            return await SendAsync(call, endpoint, request, seconds, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The entry of the script that an address belongs to: the one that says most of it.</summary>
    private async Task<(HttpEndpoint Endpoint, Uri Url)?> FindAsync(IReadOnlyList<Guid> mine, string address, CancellationToken ct)
    {
        if (mine.Count == 0 || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.UserInfo.Length > 0 || !IsPlain(address))
        {
            return null;
        }

        var found = (await store.ListEndpointsAsync(ct).ConfigureAwait(false)).Where(e => mine.Contains(e.Id)).Select(HttpEndpoint.Read)
            .Where(e => IsBelow(url, e.BaseUrl)).OrderByDescending(e => e.BaseUrl.AbsolutePath.Length).ThenBy(e => e.Key, StringComparer.Ordinal).FirstOrDefault();
        return found is null ? null : (found, url);
    }

    /// <summary>Whether an address is the one of the entry, or one below it: whole parts of the path count.</summary>
    private static bool IsBelow(Uri url, Uri entry)
    {
        var path = entry.AbsolutePath.TrimEnd('/');
        return url.Scheme == entry.Scheme && url.Port == entry.Port && string.Equals(url.IdnHost, entry.IdnHost, StringComparison.OrdinalIgnoreCase)
            && (url.AbsolutePath == path || url.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal));
    }

    /// <summary>Whether the path says where it leads: no part that goes up, also not one that only the other system would read as such.</summary>
    private static bool IsPlain(string address)
    {
        var path = address.Split('?', '#')[0];
        for (var i = 0; i < 3; i++)
        {
            if (path.Any(char.IsControl) || path.Contains('\\', StringComparison.Ordinal) || path.Split('/').Any(p => p.Split(';')[0].Trim() is "." or ".."))
            {
                return false;
            }

            path = Uri.UnescapeDataString(path);
        }

        return true;
    }

    /// <summary>Puts the body and the headers of the script and of the entry into the request; the secrets come last, in <see cref="SendAsync"/>.</summary>
    private static Error? Fill(HttpRequestMessage request, JsonElement init, HttpEndpoint endpoint)
    {
        if (init.ValueKind == JsonValueKind.Object && init.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null)
        {
            var text = body.ValueKind == JsonValueKind.String;
            var bytes = Encoding.UTF8.GetBytes(text ? body.GetString()! : body.GetRawText());
            if (bytes.Length > MaxBytes)
            {
                return Error.Create(ErrorKind.Unprocessable, ScriptErrors.PayloadTooLarge);
            }

            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(text ? MediaTypeNames.Text.Plain : MediaTypeNames.Application.Json, "utf-8");
        }

        if (init.ValueKind == JsonValueKind.Object && init.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                var value = header.Value.GetString()!;
                if (!HttpEndpoint.IsHeader(header.Name) || !HttpEndpoint.IsHeaderValue(value) || endpoint.Headers.ContainsKey(header.Name) || endpoint.SecretHeaders.ContainsKey(header.Name))
                {
                    return Error.Create(ErrorKind.Forbidden, ScriptErrors.HttpHeaderNotAllowed, ("header", header.Name));
                }

                Set(request, header.Name, value);
            }
        }

        foreach (var (name, value) in endpoint.Headers)
        {
            Set(request, name, value);
        }

        return null;
    }

    private static void Set(HttpRequestMessage request, string name, string value)
    {
        // A header of the body, like its type, has no place in a request without one.
        if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is { } content)
        {
            content.Headers.Remove(name);
            content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private async Task<Result<string>> SendAsync(ScriptCall call, HttpEndpoint endpoint, HttpRequestMessage request, int seconds, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try
        {
            var secrets = await AddSecretsAsync(request, endpoint, both.Token).ConfigureAwait(false);
            if (secrets is null)
            {
                ScriptingLog.EndpointSecretMissing(logger, endpoint.Key, call.Call.ScriptKey);
                return Error.Unavailable(ScriptErrors.HttpFailed);
            }

            // One client for each request: nothing of one script or entry, and no address checked long ago, is used for another.
            var refused = await targets.RefusedAsync(both.Token).ConfigureAwait(false);
            using var client = SecureHttp.CreateGuardedClient(
                new HttpClientOptions(endpoint.BaseUrl, Timeout.InfiniteTimeSpan, endpoint.Pin, endpoint.CaPem) { FollowRedirects = false }, refused);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, both.Token).ConfigureAwait(false);
            return await ReadAsync(response, both.Token).ConfigureAwait(false) is { } body
                ? Answer(response, body, secrets)
                : Error.Create(ErrorKind.Unprocessable, ScriptErrors.PayloadTooLarge);
        }
        catch (OperationCanceledException) when (late.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Error.Create(ErrorKind.Unavailable, ScriptErrors.HttpTimeout, ("seconds", seconds));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // The address that was refused, or what is wrong with a certificate, is for who keeps the entry.
            ScriptingLog.RequestFailed(logger, ex, endpoint.Key, call.Call.ScriptKey);
            return ex.InnerException is AddressRefusedException ? Error.Forbidden(ScriptErrors.HttpAddressNotAllowed) : Error.Unavailable(ScriptErrors.HttpFailed);
        }
    }

    /// <summary>Adds the secrets of the entry; <see langword="null"/> when one cannot be read.</summary>
    private async Task<IReadOnlyList<string>?> AddSecretsAsync(HttpRequestMessage request, HttpEndpoint endpoint, CancellationToken ct)
    {
        List<string> values = [];
        foreach (var (header, id) in endpoint.SecretHeaders)
        {
            if (vault is null || !(await vault.ReadAsync(id, HttpEndpoint.OwnerOf(endpoint.Id), "http request of a script", ct).ConfigureAwait(false)).TryGetValue(out var secret, out _))
            {
                return null;
            }

            using (secret)
            {
                var value = secret.UseAsString(s => s);
                Set(request, header, value);
                values.Add(value);
            }
        }

        return values;
    }

    /// <summary>The body of an answer; <see langword="null"/> when it is larger than one call carries.</summary>
    private static async Task<byte[]?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (body.Length + read > MaxBytes)
            {
                return null;
            }

            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    private static string Answer(HttpResponseMessage response, byte[] body, IReadOnlyList<string> secrets)
    {
        // Longest first: a part of a secret must not leave the rest of it standing.
        var hidden = secrets.SelectMany(s => s.Split(' ').Append(s)).Select(s => s.Trim()).Where(s => s.Length >= HttpEndpoint.MinSecretLength)
            .SelectMany(s => new[] { s, s.Replace("/", "\\/", StringComparison.Ordinal), JsonEncodedText.Encode(s).ToString(), JsonEncodedText.Encode(s, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(), Uri.EscapeDataString(s) })
            .Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length).ToList();
        string Hide(string text) => hidden.Aggregate(text, (t, s) => t.Replace(s, "***", StringComparison.OrdinalIgnoreCase));

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (!name.StartsWith("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                headers[Hide(name.ToLowerInvariant())] = Hide(string.Join(", ", values));
            }
        }

        return JsonSerializer.Serialize(new { status = (int)response.StatusCode, headers, body = Hide(EncodingOf(response).GetString(body)) }, _relaxed);
    }

    /// <summary>Quotes and letters as they are: an answer does not grow on its way more than it must.</summary>
    private static readonly JsonSerializerOptions _relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static Encoding EncodingOf(HttpResponseMessage response)
    {
        try
        {
            return response.Content.Headers.ContentType?.CharSet is { Length: > 0 } charset ? Encoding.GetEncoding(charset.Trim('"')) : Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }
}
