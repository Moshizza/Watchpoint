using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading.Remote;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Internal.Hosting;

/// <summary>A pairing code just created: the code is shown once and never stored.</summary>
/// <param name="Code">The code, display form.</param>
/// <param name="HostId">The id the host will pair as.</param>
/// <param name="ExpiresAt">End of validity.</param>
internal sealed record PairingCodeCreated(string Code, HostId HostId, DateTimeOffset ExpiresAt);

/// <summary>What a remote host sends to pair (<c>POST /api/v1/hosts/pair</c>).</summary>
/// <param name="Code">The pairing code as typed.</param>
/// <param name="Csr">PEM PKCS#10 request for the host's key.</param>
/// <param name="Machine">The host's machine name.</param>
/// <param name="Os">Its OS.</param>
/// <param name="Arch">Its architecture.</param>
/// <param name="HostVersion">The host program's version.</param>
internal sealed record PairRequest(string? Code, string? Csr, string? Machine, string? Os, string? Arch, string? HostVersion);

/// <summary>What a paired host receives.</summary>
/// <param name="HostId">Its id (the CN of its certificate).</param>
/// <param name="CertificatePem">Its client certificate.</param>
/// <param name="CaCertificatePem">The site CA, which the host pins.</param>
/// <param name="Addresses">The host link addresses, in the order to try them.</param>
internal sealed record PairResult(HostId HostId, string CertificatePem, string CaCertificatePem, IReadOnlyList<string> Addresses);

/// <summary>
/// Remote host pairing (IHO §8): pairing codes (hashed, single use, 15 min, burnt after 5 refused requests), the anonymous pair
/// request (10 per minute per client address), and the certificate issued from the host's CSR by the site CA.
/// </summary>
internal sealed class RemoteHostPairing(
    IPairingRepository codes,
    HostRegistry registry,
    ISiteCertificateService certificates,
    HostingOptions options,
    IAuditSink audit,
    TimeProvider time,
    ILogger<RemoteHostPairing> logger,
    IRemoteHostListener? listener = null)
{
    private const int MaxTrackedAddresses = 10_000;
    private const int MaxFieldLength = 256;
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);

    /// <summary>Creates a pairing code for a host to come, with its name and the machine it must come from (both optional).</summary>
    public async Task<Result<PairingCodeCreated>> CreateCodeAsync(LocalizedName? name, string? expectedMachine, UserId actor, CancellationToken ct)
    {
        if (expectedMachine is { Length: > MaxFieldLength })
        {
            return CommonErrors.ValidationFailed([CommonErrors.TooLongAt("/expectedMachine", MaxFieldLength)]);
        }

        // Said where the code is made, to who can do something about it; decided again when the host is paired.
        if (await registry.AdmitAsync(expectedMachine, now: false, ct).ConfigureAwait(false) is { IsSuccess: false } full)
        {
            return full.Error;
        }

        var code = PairingCode.Generate();
        PairingCode.TryNormalize(code, out var normalized);
        var now = time.GetUtcNow();
        var hostId = HostId.From(Guid.CreateVersion7(now));
        var expires = now + options.PairingCodeLifetime;
        await codes.AddCodeAsync(new PairingCodeRow(PairingCode.Hash(normalized), hostId.Value, name is null ? null : JsonSerializer.Serialize(name, JsonSerializerOptions.Web),
            string.IsNullOrWhiteSpace(expectedMachine) ? null : expectedMachine.Trim(), actor.Value, now, expires, 0, null), ct).ConfigureAwait(false);
        await codes.PurgeAsync(now - TimeSpan.FromDays(1), ct).ConfigureAwait(false);
        await audit.WriteAsync(new AuditRecord(new AuditAction("integrations.hostPairingCodeCreated"), AuditOutcome.Success,
            AuditActor.User(actor.Value, actor.Value.ToString("D")), [new AuditObjectRef("integrations.host", hostId.Value)], null,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["expectedMachine"] = expectedMachine, ["expiresAt"] = expires }),
            AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        IntegrationLog.PairingCodeCreated(logger, hostId.Value, expires, actor.Value);
        return new PairingCodeCreated(code, hostId, expires);
    }

    /// <summary>
    /// Pairs a host: checks the rate limit of <paramref name="client"/>, the code, the machine and the CSR, then issues the host's
    /// certificate and stores the host (<c>Remote</c>, <c>Unavailable</c> until its first session).
    /// </summary>
    public async Task<Result<PairResult>> PairAsync(PairRequest request, IPAddress? client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var address = client is null ? "unknown" : (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString();
        if (!Admit(address, now, out var retryAfter))
        {
            IntegrationLog.PairRefused(logger, address, "rate limited");
            return Error.Create(ErrorKind.TooManyRequests, HostingErrors.PairingRateLimited, ("retryAfter", (int)Math.Ceiling(retryAfter.TotalSeconds)));
        }

        if (!PairingCode.TryNormalize(request.Code, out var normalized))
        {
            IntegrationLog.PairRefused(logger, address, "malformed code");
            return Invalid();
        }

        var hash = PairingCode.Hash(normalized);
        var row = await codes.FindCodeAsync(hash, ct).ConfigureAwait(false);
        if (row is null || row.UsedAt is not null || row.FailedAttempts >= options.PairingCodeMaxFailures)
        {
            IntegrationLog.PairRefused(logger, address, row is null ? "unknown code" : "code used or burnt");
            return Invalid();
        }

        if (row.ExpiresAt <= now)
        {
            IntegrationLog.PairRefused(logger, address, "code expired");
            return Error.Create(ErrorKind.Validation, HostingErrors.PairingCodeExpired);
        }

        // From here the code is right: a refused request counts against it.
        var machine = request.Machine?.Trim();
        string? refusal = null;
        if (string.IsNullOrEmpty(machine) || machine.Length > MaxFieldLength
            || request.Os is { Length: > MaxFieldLength } || request.Arch is { Length: > MaxFieldLength } || request.HostVersion is { Length: > MaxFieldLength })
        {
            refusal = "missing or too long machine facts";
        }
        else if (row.ExpectedMachine is { } expected && !string.Equals(expected, machine, StringComparison.OrdinalIgnoreCase))
        {
            refusal = "machine is not the expected one";
        }

        // Not the fault of the request: it does not count against the code.
        if (refusal is null && await registry.AdmitAsync(machine, now: true, ct).ConfigureAwait(false) is { IsSuccess: false } full)
        {
            IntegrationLog.PairRefused(logger, address, "no room in the licence");
            await AuditPairAsync(AuditOutcome.Failure, row.HostId, machine, null, address, full.Error.Code.Value, ct).ConfigureAwait(false);
            return full.Error;
        }

        X509Certificate2? certificate = null;
        if (refusal is null)
        {
            var spec = new CertificateRequestSpec(row.HostId.ToString("D"), [], [], CertificateUsage.Client, options.RemoteCertificateValidity);
            var issued = await certificates.IssueFromCsrAsync(request.Csr ?? string.Empty, spec, ct).ConfigureAwait(false);
            if (issued.TryGetValue(out var value, out var error))
            {
                certificate = value;
            }
            else
            {
                refusal = "certificate request refused: " + error.Code.Value;
            }
        }

        if (refusal is not null || certificate is null)
        {
            var failures = await codes.FailCodeAsync(hash, ct).ConfigureAwait(false);
            IntegrationLog.PairRefused(logger, address, $"{refusal} (attempt {failures} of {options.PairingCodeMaxFailures})");
            await AuditPairAsync(AuditOutcome.Failure, row.HostId, machine, null, address, refusal, ct).ConfigureAwait(false);
            return Invalid();
        }

        using (certificate)
        {
            // Single use: of two requests with the same code, only one consumes it.
            if (!await codes.ConsumeCodeAsync(hash, now, options.PairingCodeMaxFailures, ct).ConfigureAwait(false))
            {
                IntegrationLog.PairRefused(logger, address, "code used meanwhile");
                return Invalid();
            }

            var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            var name = row.Name is { } stored ? JsonSerializer.Deserialize<LocalizedName>(stored, JsonSerializerOptions.Web) ?? LocalizedName.Of(machine!) : LocalizedName.Of(machine!);
            var added = await registry.AddRemoteAsync(new HostRow(row.HostId, HostRegistry.RemoteKind, name, true, machine, null)
            {
                Os = request.Os,
                Arch = request.Arch,
                Version = request.HostVersion,
                CertThumbprint = thumbprint,
                CertNotAfter = certificate.NotAfter.ToUniversalTime(),
            }, ct).ConfigureAwait(false);
            if (!added.TryGetValue(out var replaced, out var notAdded))
            {
                return notAdded;
            }

            // The first paired host: the link it connects to starts listening before it gets the addresses.
            if (listener is not null)
            {
                await listener.StartAsync(ct).ConfigureAwait(false);
            }

            await AuditPairAsync(AuditOutcome.Success, row.HostId, machine, thumbprint, address, null, ct, replaced).ConfigureAwait(false);
            IntegrationLog.HostPaired(logger, row.HostId, machine!, address);
            return new PairResult(HostId.From(row.HostId), certificate.ExportCertificatePem(), certificates.GetCaCertificate().ExportCertificatePem(),
                RemoteAddresses(options));
        }
    }

    /// <summary>The host link addresses given to hosts: <c>Hosts:Remote:PublicAddresses</c>, else <c>https://&lt;machine&gt;:&lt;port&gt;</c> per listener.</summary>
    public static IReadOnlyList<string> RemoteAddresses(HostingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.RemotePublicAddresses.Count > 0)
        {
            return options.RemotePublicAddresses;
        }

        var machine = Dns.GetHostName();
        return [.. options.RemoteUrls
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? $"https://{machine}:{uri.Port}" : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)];
    }

    private static Error Invalid() => Error.Create(ErrorKind.Validation, HostingErrors.PairingCodeInvalid);

    private async Task AuditPairAsync(AuditOutcome outcome, Guid hostId, string? machine, string? thumbprint, string address, string? refusal, CancellationToken ct, HostId? replaces = null) =>
        await audit.WriteAsync(new AuditRecord(new AuditAction("integrations.hostPaired"), outcome,
            AuditActor.System("remote-host:" + machine), [new AuditObjectRef("integrations.host", hostId)], refusal,
            JsonSerializer.SerializeToElement(new Dictionary<string, string?> { ["machine"] = machine, ["thumbprint"] = thumbprint, ["address"] = address, ["replaces"] = replaces?.ToString() }),
            AuditSeverity.Sensitive), ct).ConfigureAwait(false);

    /// <summary>A fixed one-minute window per client address.</summary>
    private bool Admit(string address, DateTimeOffset now, out TimeSpan retryAfter)
    {
        if (_windows.Count > MaxTrackedAddresses)
        {
            foreach (var stale in _windows.Where(w => now - w.Value.Start >= TimeSpan.FromMinutes(1)).Select(w => w.Key).ToList())
            {
                _windows.TryRemove(stale, out _);
            }
        }

        var window = _windows.GetOrAdd(address, _ => new Window(now));
        lock (window)
        {
            if (now - window.Start >= TimeSpan.FromMinutes(1))
            {
                window.Start = now;
                window.Count = 0;
            }

            retryAfter = window.Start + TimeSpan.FromMinutes(1) - now;
            return ++window.Count <= options.PairRequestsPerMinute;
        }
    }

    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; set; } = start;

        public int Count { get; set; }
    }
}
