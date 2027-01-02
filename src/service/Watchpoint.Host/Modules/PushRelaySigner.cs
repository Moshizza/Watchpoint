using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Notifications.Contracts.Push;

namespace Watchpoint.Host.Modules;

/// <summary>Connects the push relay's client of the notifications with the key of the installation, which the licensing module has (spec PSH §3.2).</summary>
internal sealed class PushRelaySigner(IPushRelaySignature signature) : IPushRelaySigner
{
    public Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? site, ReadOnlyMemory<byte> body, CancellationToken ct) =>
        signature.SignAsync(method, path, site, body, ct);
}
