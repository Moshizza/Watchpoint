using System.Collections.Concurrent;
using System.Security.Cryptography;
using Grpc.Core;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// Where a remote host's instances get their packages (IHO §9): the local cache, else <c>FetchPackage</c> from the node, verified
/// again here before it is cached. One fetch per package version at a time.
/// </summary>
/// <param name="cache">The package cache.</param>
/// <param name="fetch">Streams a package from the node.</param>
/// <param name="inUse">The package folders loaded now.</param>
internal sealed class RemotePackageSource(
    PackageCache cache,
    Func<FetchPackageRequest, CancellationToken, IAsyncEnumerable<PackageChunk>> fetch,
    Func<IReadOnlySet<string>> inUse)
{
    /// <summary>The fault when the package could not be received.</summary>
    public const string TransferFailed = "iho.package.transfer_failed";

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fetches = new(StringComparer.Ordinal);

    /// <summary>The verified folder of a package version, fetched first if it is not cached.</summary>
    /// <exception cref="HostFaultException">The package could not be fetched or is not trusted.</exception>
    public async Task<string> ResolveAsync(string id, string version, string sha256, CancellationToken ct)
    {
        if (cache.Find(id, version, sha256) is { } cached)
        {
            return cached;
        }

        var gate = _fetches.GetOrAdd($"{id}@{version}#{sha256}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cache.Find(id, version, sha256) is { } fetchedMeanwhile)
            {
                return fetchedMeanwhile;
            }

            var incoming = Path.Join(cache.Root, ".incoming");
            Directory.CreateDirectory(incoming);
            var file = Path.Join(incoming, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".zip");
            try
            {
                string? failure;
                try
                {
                    failure = await PackageReceiver.ReceiveAsync(fetch(new FetchPackageRequest { PackageId = id, Version = version, Sha256 = sha256 }, ct), file, ct).ConfigureAwait(false);
                }
                catch (RpcException ex)
                {
                    failure = $"{ex.StatusCode}: {ex.Status.Detail}";
                }
                catch (IOException ex)
                {
                    failure = ex.Message;
                }

                if (failure is not null)
                {
                    throw new HostFaultException(TransferFailed, $"{id} {version}: {failure}", Integration.Abstractions.Model.FailureCategory.Unreachable);
                }

                var (folder, error, reason) = cache.Install(id, version, sha256, file, inUse());
                return folder ?? throw new HostFaultException(error ?? TransferFailed, $"{id} {version}: {reason}", Integration.Abstractions.Model.FailureCategory.RefusedBySystem);
            }
            finally
            {
                File.Delete(file);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>A request the host answers with a fault of its own (IHO §12) rather than a connector fault.</summary>
/// <param name="code">The fault code.</param>
/// <param name="detail">Why.</param>
/// <param name="failure">The failure category.</param>
internal sealed class HostFaultException(string code, string detail, Integration.Abstractions.Model.FailureCategory failure) : Exception(detail)
{
    public string Code { get; } = code;

    public Integration.Abstractions.Model.FailureCategory Failure { get; } = failure;
}
