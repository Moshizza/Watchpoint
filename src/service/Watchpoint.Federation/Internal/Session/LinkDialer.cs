using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>
/// Dials the links that this site dials (spec FED §4): one node of a cluster for each link, the addresses in their order, again after 1, 2, 4… up to 60 s.
/// A link that was up is dialled again after 1 s.
/// </summary>
internal sealed class LinkDialer(LinkStore links, LinkSessions sessions, LinkStates states, ISiteCertificateService certificates, ILeaseGate leases, TimeProvider time, ILogger<LinkDialer> logger)
    : IAsyncDisposable
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan _longestPause = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _validity = TimeSpan.FromDays(30);

    private readonly Lock _lock = new();
    private readonly Dictionary<FederationLinkId, (LinkEntry Entry, CancellationTokenSource Stop, Task Work)> _dialled = [];
    private bool _started;

    public void Start()
    {
        _started = true;
        links.Changed += Sync;
        Sync();
    }

    public async Task StopAsync()
    {
        links.Changed -= Sync;
        Task[] work;
        lock (_lock)
        {
            _started = false;
            work = [.. _dialled.Values.Select(d => d.Work)];
            foreach (var id in _dialled.Keys.ToList())
            {
                Remove(id);
            }
        }

        await Task.WhenAll(work).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void Sync()
    {
        lock (_lock)
        {
            if (!_started)
            {
                return;
            }

            var wanted = links.Entries.Where(e => e.Link is { Dials: true, Status: FederationLinkStatus.Paired }).ToDictionary(e => e.Link.Id);
            foreach (var (id, dialled) in _dialled.ToList())
            {
                // Another name does not matter, another address does.
                if (!wanted.TryGetValue(id, out var entry) || !entry.Link.Addresses.SequenceEqual(dialled.Entry.Link.Addresses))
                {
                    Remove(id);
                }
            }

            foreach (var (id, entry) in wanted.Where(w => !_dialled.ContainsKey(w.Key)))
            {
                var stop = new CancellationTokenSource();
                _dialled[id] = (entry, stop, Task.Run(() => DialAsync(entry, stop.Token), CancellationToken.None));
            }
        }
    }

    private void Remove(FederationLinkId id)
    {
        _dialled.Remove(id, out var dialled);
        dialled.Stop.Cancel();
        _ = dialled.Work.ContinueWith(_ => dialled.Stop.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task DialAsync(LinkEntry entry, CancellationToken stop)
    {
        X509Certificate2? certificate = null;
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var lost = await leases.WaitUntilHeldAsync("federation-" + entry.Link.Id.Value.ToString("N"), stop).ConfigureAwait(false);
                using var held = CancellationTokenSource.CreateLinkedTokenSource(stop, lost);
                while (!held.IsCancellationRequested)
                {
                    if (certificate is null || time.GetUtcNow() >= certificate.NotBefore.ToUniversalTime() + ((certificate.NotAfter - certificate.NotBefore) * 2 / 3))
                    {
                        certificate?.Dispose();
                        certificate = await certificates.IssueAsync(new CertificateRequestSpec(LinkTrust.DialerName(entry.Link.Id), [], [], CertificateUsage.Client, _validity), held.Token)
                            .ConfigureAwait(false);
                    }

                    failures = await DialOnceAsync(entry, certificate, held.Token).ConfigureAwait(false) ? 0 : failures + 1;
                    await Task.Delay(Pause(failures), time, held.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped, or another node dials from now on.
            }
#pragma warning disable CA1031 // The database or the certificates: the link is dialled as long as it is there.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FederationLog.DiallingFailed(logger, ex, entry.Link.Id.Value);
                await Task.Delay(Pause(++failures), time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        certificate?.Dispose();
    }

    /// <summary>Tries each address once.</summary>
    /// <returns>Whether the two sites were connected.</returns>
    private async Task<bool> DialOnceAsync(LinkEntry entry, X509Certificate2 certificate, CancellationToken ct)
    {
        var reason = FedErrors.LinkUnreachableCode;
        foreach (var address in entry.Link.Addresses)
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                KeepAlivePingDelay = TimeSpan.FromSeconds(20),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ClientCertificates = [certificate],
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                    RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 s && LinkTrust.IsListener(s, entry.PeerCa!, time.GetUtcNow()),
                },
            };
            using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = MaxMessageBytes, MaxSendMessageSize = MaxMessageBytes });
            try
            {
                using var call = new SiteLink.SiteLinkClient(channel).Session(cancellationToken: CancellationToken.None);
                var (ended, connected) = await sessions.RunAsync(entry, call.ResponseStream, call.RequestStream.WriteAsync, dials: true, ct).ConfigureAwait(false);
                if (connected)
                {
                    return true;
                }

                // What a site said counts more than that another address is silent.
                reason = ended == FedErrors.LinkUnreachableCode ? reason : ended;
            }
            catch (Exception ex) when (ex is RpcException or HttpRequestException or IOException)
            {
                FederationLog.NoAnswer(logger, ex, entry.Link.Id.Value, address);
            }
        }

        ct.ThrowIfCancellationRequested();
        await states.FailedAsync(entry.Link.Id, reason, ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>With some chance in it: many children of a central that comes back do not all dial at once.</summary>
    private static TimeSpan Pause(int failures)
    {
        var seconds = Math.Min(_longestPause.TotalSeconds, Math.Pow(2, Math.Min(failures, 10) - 1));
        return TimeSpan.FromSeconds(Math.Max(1, seconds * (0.75 + (RandomNumberGenerator.GetInt32(0, 500) / 1000.0))));
    }
}
