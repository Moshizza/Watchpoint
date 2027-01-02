using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Shutdown;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>The <c>pair</c> command's arguments.</summary>
/// <param name="Code">The pairing code as typed.</param>
/// <param name="Address">The cluster's address (<c>https://…</c>).</param>
/// <param name="CaFingerprint">The site CA's expected SHA-256 fingerprint (unattended installs), or <see langword="null"/> to ask.</param>
/// <param name="DataDirectory">The host's data folder.</param>
internal sealed record PairArguments(string Code, Uri Address, string? CaFingerprint, string DataDirectory);

/// <summary>
/// Pairs this machine as a remote host (IHO §8 steps 2–4): fetches the site CA from the address and has its fingerprint confirmed
/// (by a person, or against <c>--ca-fingerprint</c>; a mismatch aborts), generates the host's ECDSA P-256 key, sends the pair
/// request over TLS that must chain to the confirmed CA or the OS trust store, checks what comes back (the same CA, a certificate
/// for this key chaining to it) and stores it. The key never leaves the machine.
/// </summary>
/// <param name="handlers">Creates the HTTP handler: for a pinned CA, or for none (only the CA fetch).</param>
/// <param name="input">Where the confirmation is read.</param>
/// <param name="output">Where the fingerprint and outcome are written.</param>
/// <param name="time">The clock.</param>
internal sealed class HostPairing(Func<X509Certificate2?, HttpMessageHandler> handlers, TextReader input, TextWriter output, TimeProvider time)
{
    /// <summary>Exit code: paired.</summary>
    public const int Paired = 0;

    /// <summary>Exit code: the fingerprint was not confirmed or does not match.</summary>
    public const int NotConfirmed = 10;

    /// <summary>Exit code: the node refused the request.</summary>
    public const int Refused = 11;

    /// <summary>Exit code: the node could not be reached or answered something unusable.</summary>
    public const int Failed = 12;

    /// <summary>Runs the pairing.</summary>
    public async Task<int> RunAsync(PairArguments arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var store = new RemoteHostStore(arguments.DataDirectory);
        using var folder = new DataFolderLock(store.Directory);
        try
        {
            // Before the code is used: two pairings at once would each use one and keep the files of one.
            store.CreateDirectory();
            if (!folder.TryTake())
            {
                await output.WriteLineAsync(store.InUse).ConfigureAwait(false);
                return HostExitCodes.FolderInUse;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"The data folder {store.Directory} cannot be used: {ex.Message}").ConfigureAwait(false);
            return Failed;
        }

        if (store.IsPaired)
        {
            await output.WriteLineAsync($"This machine is already paired (data in {store.Directory}). Delete the host on the node and its data folder to pair again.").ConfigureAwait(false);
            return Refused;
        }

        // 1. The CA, confirmed.
        X509Certificate2 ca;
        try
        {
            using var anyServer = new HttpClient(handlers(null), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
            var fetched = await anyServer.GetFromJsonAsync<CaResponse>(new Uri(arguments.Address, "/api/v1/system/ca"), ct).ConfigureAwait(false);
            ca = X509Certificate2.CreateFromPem(fetched?.Pem ?? throw new InvalidDataException("no CA in the answer"));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException or CryptographicException or TaskCanceledException)
        {
            await output.WriteLineAsync($"Cannot read the site CA from {arguments.Address}: {ex.Message}").ConfigureAwait(false);
            return Failed;
        }

        using (ca)
        {
            var fingerprint = ServerTrust.Fingerprint(ca);
            if (!await ConfirmAsync(fingerprint, arguments.CaFingerprint).ConfigureAwait(false))
            {
                return NotConfirmed;
            }

            // 2. The key and its request.
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var machine = Environment.MachineName;
            var request = new CertificateRequest(new X500DistinguishedName("CN=" + X500Escape(machine)), key, HashAlgorithmName.SHA256);
            var body = new PairBody(arguments.Code, request.CreateSigningRequestPem(), machine, RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), typeof(HostPairing).Assembly.GetName().Version?.ToString() ?? "0.0.0");

            // 3. The pair request, to a server the confirmed CA (or the OS) vouches for.
            PairAnswer? answer;
            try
            {
                using var pinned = new HttpClient(handlers(ca), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
                using var response = await pinned.PostAsJsonAsync(new Uri(arguments.Address, "/api/v1/hosts/pair"), body, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var problem = await ReadProblemAsync(response, ct).ConfigureAwait(false);
                    await output.WriteLineAsync($"The node refused the pairing ({(int)response.StatusCode}): {problem}").ConfigureAwait(false);
                    return response.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError ? Failed : Refused;
                }

                answer = await response.Content.ReadFromJsonAsync<PairAnswer>(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                await output.WriteLineAsync($"The pair request failed: {ex.Message}").ConfigureAwait(false);
                return Failed;
            }

            // 4. What came back must be for this key, from the confirmed CA.
            if (Check(answer, ca, key, time.GetUtcNow()) is { } problemWithAnswer)
            {
                await output.WriteLineAsync($"The node's answer is not usable: {problemWithAnswer}").ConfigureAwait(false);
                return Failed;
            }

            store.Save(new RemoteHostConfig(answer!.HostId!, answer.Addresses!, answer.CaCertificate!, answer.Certificate!), key);
            await output.WriteLineAsync($"Paired as host {answer.HostId}. Data in {store.Directory}. Install the service with: service install").ConfigureAwait(false);
            return Paired;
        }
    }

    /// <summary>Checks a pair answer: a host id, https addresses, the confirmed CA, a client certificate for <paramref name="key"/> with the host id as CN, chaining to the CA.</summary>
    internal static string? Check(PairAnswer? answer, X509Certificate2 ca, ECDsa key, DateTimeOffset now)
    {
        if (answer is not { HostId.Length: > 0, Certificate.Length: > 0, CaCertificate.Length: > 0, Addresses.Count: > 0 })
        {
            return "incomplete";
        }

        if (!Guid.TryParseExact(answer.HostId, "D", out _))
        {
            return "invalid host id";
        }

        if (answer.Addresses.Any(a => !Uri.TryCreate(a, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
        {
            return "an address is not an https URL";
        }

        try
        {
            using var returnedCa = X509Certificate2.CreateFromPem(answer.CaCertificate);
            if (!returnedCa.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span))
            {
                return "the CA differs from the confirmed one";
            }

            using var certificate = X509Certificate2.CreateFromPem(answer.Certificate);
            return HostCertificates.Problem(certificate, key, answer.HostId, ca, now);
        }
        catch (CryptographicException ex)
        {
            return ex.Message;
        }
    }

    private async Task<bool> ConfirmAsync(string fingerprint, string? expected)
    {
        if (expected is not null)
        {
            if (string.Equals(ServerTrust.NormalizeFingerprint(expected), fingerprint, StringComparison.Ordinal))
            {
                return true;
            }

            await output.WriteLineAsync($"The site CA's fingerprint {ServerTrust.Display(fingerprint)} does not match --ca-fingerprint; pairing aborted.").ConfigureAwait(false);
            return false;
        }

        await output.WriteLineAsync($"Site CA fingerprint (SHA-256): {ServerTrust.Display(fingerprint)}").ConfigureAwait(false);
        await output.WriteLineAsync("Compare it with the one shown in Watchpoint (Settings > Integration hosts). Trust this CA? [yes/no]").ConfigureAwait(false);
        var answer = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
        if (string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        await output.WriteLineAsync("Not confirmed; pairing aborted.").ConfigureAwait(false);
        return false;
    }

    private static async Task<string> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            var code = problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty("code", out var c) ? c.GetString() : null;
            var title = problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty("title", out var t) ? t.GetString() : null;
            return string.Join(" ", new[] { code, title }.Where(s => !string.IsNullOrEmpty(s))) is { Length: > 0 } text ? text : response.ReasonPhrase ?? string.Empty;
        }
        catch (JsonException)
        {
            return response.ReasonPhrase ?? string.Empty;
        }
    }

    private static string X500Escape(string value) =>
        new string([.. value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')]) is { Length: > 0 } safe ? safe : "host";

    private sealed record CaResponse([property: JsonPropertyName("pem")] string? Pem);

    private sealed record PairBody(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("csr")] string Csr,
        [property: JsonPropertyName("machine")] string Machine,
        [property: JsonPropertyName("os")] string Os,
        [property: JsonPropertyName("arch")] string Arch,
        [property: JsonPropertyName("hostVersion")] string HostVersion);
}

/// <summary>The node's answer to a pair request.</summary>
/// <param name="HostId">The host's id.</param>
/// <param name="Certificate">Its certificate (PEM).</param>
/// <param name="CaCertificate">The site CA (PEM).</param>
/// <param name="Addresses">The host link addresses.</param>
internal sealed record PairAnswer(
    [property: JsonPropertyName("hostId")] string? HostId,
    [property: JsonPropertyName("certificate")] string? Certificate,
    [property: JsonPropertyName("caCertificate")] string? CaCertificate,
    [property: JsonPropertyName("addresses")] IReadOnlyList<string>? Addresses);
