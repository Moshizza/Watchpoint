using System.Globalization;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Requests;

/// <inheritdoc cref="IPushRelaySignature" />
internal sealed class PushRelaySigner(InstallationKey key, InstallationIdProvider installation, TimeProvider time) : IPushRelaySignature
{
    public async Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? site, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var (sender, now) = (site ?? installation.Current, time.GetUtcNow().ToUnixTimeMilliseconds());
        var signed = await key.SignAsync(PushRelaySignature.Content(method, path, sender, now, body.Span), ct).ConfigureAwait(false);
        if (!signed.TryGetValue(out var signature, out var error))
        {
            return error;
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PushRelaySignature.SiteHeader] = sender,
            [PushRelaySignature.TimeHeader] = now.ToString(CultureInfo.InvariantCulture),
            [PushRelaySignature.SignatureHeader] = signature,
        };
    }
}
