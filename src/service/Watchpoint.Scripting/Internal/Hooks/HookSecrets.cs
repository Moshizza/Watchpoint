using System.Security.Cryptography;
using Watchpoint.Automations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>The secrets of the webhooks of scripts, one for each (SCR §8).</summary>
internal sealed class HookSecrets(ISecretVault? vault = null)
{
    private static readonly byte[] _nobody = RandomNumberGenerator.GetBytes(43);
    private static readonly SecretId _none = SecretId.New();

    /// <summary>Whether a request was signed with the secret of a webhook. A script that does not exist is asked about like any other.</summary>
    /// <param name="script">The script, or none.</param>
    /// <param name="hook">The name of the webhook.</param>
    /// <param name="signature">The signature.</param>
    /// <param name="body">The bytes as they came.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether it was; <see langword="null"/> when there is no secret.</returns>
    public async Task<bool?> MatchesAsync(Guid script, string hook, HookSignature signature, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        // Read and compared also when there is none: how long the answer takes says nothing.
        var known = await FindAsync(script, hook, ct).ConfigureAwait(false);
        using var secret = vault is not null
            && (await vault.ReadAsync(known?.Id ?? _none, Owner(script), "webhook of a script", ct).ConfigureAwait(false)).TryGetValue(out var value, out _) ? value : null;
        if (secret is null)
        {
            signature.Matches(_nobody, body.Span);
            return null;
        }

        return secret.Use(s => signature.Matches(s, body.Span));
    }

    /// <summary>Makes the secret, or another one in its place: the old one counts no more.</summary>
    /// <param name="script">The script.</param>
    /// <param name="hook">The name of the webhook.</param>
    /// <param name="value">The secret.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or what the vault says.</returns>
    public async Task<Kernel.Results.Result> SetAsync(Guid script, string hook, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        if (vault is null)
        {
            return Kernel.Results.Result.Failure(Kernel.Results.CommonErrors.Unavailable("secrets"));
        }

        if (await FindAsync(script, hook, ct).ConfigureAwait(false) is { } known)
        {
            return await vault.ReplaceAsync(known.Id, known.Owner, value, null, ct).ConfigureAwait(false);
        }

        var made = await vault.CreateAsync(NameOf(hook), SecretKind.Token, Owner(script), value, null, ct).ConfigureAwait(false);
        return made.IsSuccess ? Kernel.Results.Result.Success() : Kernel.Results.Result.Failure(made.Error);
    }

    /// <summary>Deletes the secrets of a script, except those of some webhooks.</summary>
    /// <param name="script">The script.</param>
    /// <param name="hooks">The webhooks it has.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task KeepOnlyAsync(Guid script, IReadOnlyCollection<string> hooks, CancellationToken ct)
    {
        var names = hooks.Select(NameOf).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in vault is null ? [] : (await vault.ListAsync(Owner(script), ct).ConfigureAwait(false)).Where(s => !names.Contains(s.Name)))
        {
            await vault!.DeleteAsync(gone.Id, gone.Owner, ct).ConfigureAwait(false);
        }
    }

    private static string NameOf(string hook) => "script-hook/" + hook;

    private static SecretOwner Owner(Guid script) => new("Scripting.Hooks", script);

    /// <summary>The secret; of two that were made in the same moment on two nodes, the last one.</summary>
    private async Task<SecretMetadata?> FindAsync(Guid script, string hook, CancellationToken ct) => vault is null ? null
        : (await vault.ListAsync(Owner(script), ct).ConfigureAwait(false)).Where(s => s.Name == NameOf(hook)).OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id.Value).FirstOrDefault();
}
