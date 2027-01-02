using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Federation.Internal.Pairing;

/// <summary>Answers an invitation at the inviting site.</summary>
internal interface IPairingClient
{
    /// <summary>Tries the addresses in order. Sends nothing to a server that is not a listener of the site whose CA is in the invitation.</summary>
    Task<Result<PairAnswer>> PairAsync(Invitation invitation, PairRequest request, CancellationToken ct);
}

internal sealed class PairingClient(TimeProvider time, ILogger<PairingClient> logger) : IPairingClient
{
    public const string Path = "/federation/v1/pair";
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    public async Task<Result<PairAnswer>> PairAsync(Invitation invitation, PairRequest request, CancellationToken ct)
    {
        string? wrong = null;
        using var handler = FederationTls.Handler(server => LinkTrust.IsListener(server, invitation.Ca, time.GetUtcNow()), _timeout);
        using var client = new HttpClient(handler) { Timeout = _timeout, MaxResponseContentBufferSize = 65_536 };
        foreach (var address in invitation.Addresses)
        {
            try
            {
                using var response = await client.PostAsJsonAsync(new Uri(new Uri(address), Path), request, JsonSerializerOptions.Web, ct).ConfigureAwait(false);
                if (await response.Content.ReadFromJsonAsync<PairAnswer>(JsonSerializerOptions.Web, ct).ConfigureAwait(false) is { } answer
                    && (answer.Error is not null || response.IsSuccessStatusCode))
                {
                    return answer;
                }

                FederationLog.PairingFailed(logger, address, "HTTP " + (int)response.StatusCode);
            }
            catch (HttpRequestException ex)
            {
                wrong = ex.InnerException is AuthenticationException ? address : wrong;
                FederationLog.PairingFailed(logger, address, ex.Message);
            }
            catch (Exception ex) when (ex is JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                FederationLog.PairingFailed(logger, address, ex.Message);
            }
        }

        return wrong is null ? FedErrors.PairingUnreachable(invitation.Addresses) : FedErrors.PairingWrongSite(wrong);
    }
}
