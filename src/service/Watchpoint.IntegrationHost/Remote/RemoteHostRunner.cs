using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Shutdown;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>Checks on the host's own certificates.</summary>
internal static class HostCertificates
{
    private static readonly Oid _clientAuthentication = new("1.3.6.1.5.5.7.3.2");

    /// <summary>Why a certificate the node issued for this host is not usable, or <see langword="null"/>: it must be for <paramref name="key"/>, name the host id as CN, carry client authentication and chain to the site CA.</summary>
    public static string? Problem(X509Certificate2 certificate, ECDsa key, string hostId, X509Certificate2 ca, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!RemoteHostStore.Matches(certificate, key))
        {
            return "the certificate is not for this host's key";
        }

        if (!string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), hostId, StringComparison.Ordinal))
        {
            return "the certificate is not for this host id";
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(_clientAuthentication);
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        return chain.Build(certificate) && chain.ChainElements[^1].Certificate.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span)
            ? null
            : "the certificate does not chain to the site CA for client authentication";
    }

    /// <summary>Whether a certificate is at or past 2/3 of its validity (IHO §8 step 5).</summary>
    public static bool RenewalDue(X509Certificate2 certificate, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var from = new DateTimeOffset(certificate.NotBefore.ToUniversalTime());
        var until = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
        return now >= from + ((until - from) * 2 / 3);
    }
}

/// <summary>
/// Renews a remote host's certificate over its session (IHO §8 step 5): when 2/3 of its validity has passed (checked at every
/// Welcome and every 6 hours), a new key is generated and its CSR sent; the certificate the node returns is checked, stored with
/// the key (<see cref="RemoteHostStore.SaveRenewed"/>) and used from the next link on. A refusal or a failure is logged and tried
/// again at the next check; the old certificate stays valid meanwhile (the node keeps it until the new one is first used).
/// </summary>
internal sealed partial class CertificateRenewal(RemoteHostStore store, RemoteHostConfig config, RemoteLink link, TimeProvider time, ILogger logger)
{
    /// <summary>How often the certificate's age is checked while the host runs.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(2);
    private int _running;

    /// <summary>Gets the configuration as last stored.</summary>
    public RemoteHostConfig Config { get; private set; } = config;

    /// <summary>Renews the certificate if it is due; returns whether it was renewed.</summary>
    public async Task<bool> RenewIfDueAsync(HostSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!HostCertificates.RenewalDue(link.Identity, time.GetUtcNow()) || Interlocked.Exchange(ref _running, 1) == 1)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var csr = new CertificateRequest(new X500DistinguishedName("CN=" + Config.HostId), key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
            using var timeout = new CancellationTokenSource(_answerTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var issued = await session.RenewCertificateAsync(csr, linked.Token).ConfigureAwait(false);
            if (issued.Refusal is { Code.Length: > 0 } refusal)
            {
                LogRenewalFailed(logger, refusal.Code);
                return false;
            }

            using var certificate = X509Certificate2.CreateFromPem(issued.CertificatePem);
            if (HostCertificates.Problem(certificate, key, Config.HostId, link.Ca, time.GetUtcNow()) is { } problem)
            {
                LogRenewalFailed(logger, problem);
                return false;
            }

            Config = store.SaveRenewed(Config, issued.CertificatePem, key);
            link.SetIdentity(RemoteHostStore.Identity(certificate, key));
            LogRenewed(logger, certificate.NotAfter.ToUniversalTime());
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or CryptographicException or UnauthorizedAccessException)
        {
            LogRenewalFailed(logger, ex.Message);
            return false;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    [LoggerMessage(20, LogLevel.Information, "Host certificate renewed; valid until {NotAfter:O}")]
    private static partial void LogRenewed(ILogger logger, DateTime notAfter);

    [LoggerMessage(21, LogLevel.Warning, "Host certificate renewal failed: {Reason}; tried again later")]
    private static partial void LogRenewalFailed(ILogger logger, string reason);
}

/// <summary>
/// Runs a paired remote host (IHO §8–10, <c>run</c> command): its session over the mTLS link (addresses in order, backoff), the
/// durable observation buffer, packages fetched into the local cache, certificate renewal. Exits only when the node shuts it down
/// or the process stops; the service manager starts it again.
/// </summary>
internal static partial class RemoteHostRunner
{
    /// <summary>Runs the host from its data folder.</summary>
    /// <returns>The exit code (<see cref="HostExitCodes"/>).</returns>
    public static async Task<int> RunAsync(string dataDirectory, bool restartedByService, ILoggerFactory loggers, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        var logger = loggers.CreateLogger("Watchpoint.IntegrationHost.Remote");
        var store = new RemoteHostStore(dataDirectory);
        using var folder = new DataFolderLock(store.Directory);
        RemoteHostConfig config;
        X509Certificate2 identity;
        try
        {
            // First what makes no file: a folder that is not paired stays as it is.
            if (store.IsPaired && !folder.TryTake())
            {
                LogFolderInUse(logger, store.InUse);
                return HostExitCodes.FolderInUse;
            }

            config = store.Load() ?? throw new InvalidDataException($"not paired (no configuration in {store.Directory})");
            identity = store.LoadIdentity(config);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LogNotReady(logger, ex.Message);
            return HostExitCodes.NotPaired;
        }

        if (!folder.IsProven)
        {
            LogFolderUnprotected(logger, store.Directory);
        }

        using var link = new RemoteLink(config, identity, time);
        var keys = new HostPackageKeys(time);
        var cache = new PackageCache(store.PackagesDirectory, keys, time);
        using var buffer = new ObservationBuffer(store.BufferFile, BufferLimits.Default, time);
        var renewal = new CertificateRenewal(store, config, link, time, logger);
        HostSession? current = null;
        var packages = new RemotePackageSource(cache, link.FetchPackage, () => current?.Packages.Folders() ?? new HashSet<string>());
        var options = new HostOptions { HostId = config.HostId, Endpoint = config.Addresses[0], Remote = true, RestartedByService = restartedByService };
        await using var session = new HostSession(options, time, loggers, buffer)
        {
            Schedule = link.Addresses,
            ForceExit = () => Environment.Exit(HostExitCodes.Restart),
            ResolvePackage = (init, c) => packages.ResolveAsync(init.Info.PackageId, init.Info.PackageVersion, init.PackageSha256, c),
            Welcomed = welcome =>
            {
                keys.SetSite([.. welcome.PackageKeys.Select(ToModel)], welcome.AllowDevelopmentPackages);
                if (current is { } running)
                {
                    _ = renewal.RenewIfDueAsync(running, ct);
                }
            },
        };
        current = session;
        LogStarting(logger, config.HostId, string.Join(", ", config.Addresses));
        using var checks = new PeriodicTimer(CertificateRenewal.CheckInterval, time);
        var periodic = CheckRenewalAsync(checks, renewal, session, ct);
        var exit = await session.RunAsync(link.Open, ct).ConfigureAwait(false);
        checks.Dispose();
        await periodic.ConfigureAwait(false);
        return exit;
    }

    /// <summary>A site package key from <c>Welcome</c>.</summary>
    internal static PackageKey ToModel(SitePackageKey key) => new(
        key.KeyId,
        key.PublicKey.ToByteArray(),
        key.Development,
        key.NotBeforeUs == 0 ? null : WpValueProto.FromMicroseconds(key.NotBeforeUs),
        key.NotAfterUs == 0 ? null : WpValueProto.FromMicroseconds(key.NotAfterUs));

    private static async Task CheckRenewalAsync(PeriodicTimer timer, CertificateRenewal renewal, HostSession session, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await renewal.RenewIfDueAsync(session, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    [LoggerMessage(22, LogLevel.Information, "Remote host {HostId} starting; node addresses {Addresses}")]
    private static partial void LogStarting(ILogger logger, string hostId, string addresses);

    [LoggerMessage(23, LogLevel.Critical, "Remote host cannot start: {Reason}")]
    private static partial void LogNotReady(ILogger logger, string reason);

    [LoggerMessage(24, LogLevel.Critical, "{Reason}")]
    private static partial void LogFolderInUse(ILogger logger, string reason);

    [LoggerMessage(25, LogLevel.Warning, "The data folder {Folder} may not be protected against a second host: its file system does not hold locks as a local disk does. Put it on a local disk of this computer (--data)")]
    private static partial void LogFolderUnprotected(ILogger logger, string folder);
}
