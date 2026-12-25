using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>A join token as shown once to the administrator.</summary>
/// <param name="Id">The token id.</param>
/// <param name="Value">The full token to give to <c>wpctl cluster join</c>.</param>
/// <param name="ExpiresAt">When it expires.</param>
internal sealed record IssuedJoinToken(Guid Id, string Value, DateTimeOffset ExpiresAt)
{
    /// <summary>Without the value: it must not get into a log by accident.</summary>
    public override string ToString() => $"join token {Id:D}";
}

/// <summary>A stored join token.</summary>
/// <param name="Id">Its id.</param>
/// <param name="SealedKey">
/// The SHA-256 of its secret, under the master key: whoever has that hash can join, so a copy of the bucket alone must not give it.
/// </param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="ExpiresAt">When it expires.</param>
/// <param name="CreatedBy">Who made it.</param>
/// <param name="WithoutWitness">Whether they accepted two nodes without a witness.</param>
internal sealed record JoinTokenRecord(Guid Id, byte[] SealedKey, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, Guid? CreatedBy, bool WithoutWitness);

/// <summary>A token somebody proved to know; still to be used up.</summary>
internal sealed class ProvedJoinToken(JoinTokenRecord record, KvEntry entry, SecretValue key) : IDisposable
{
    public JoinTokenRecord Record => record;

    public KvEntry Entry => entry;

    public SecretValue Key => key;

    public void Dispose() => key.Dispose();
}

/// <summary>
/// Join tokens (spec CLU §4): created on any node, valid 15 minutes, single use; stored in the KV bucket <c>wp_join_tokens</c> so that any node can take
/// them. Using one up deletes it with a compare-and-set, so of two joins with one token only one succeeds. Unknown, used, expired and wrong are one answer.
/// </summary>
internal sealed class JoinService(IClusterKv tokens, IClusterJoinSecrets secrets, TimeProvider time)
{
    /// <summary>The validity of a join token.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(15);

    /// <summary>Creates a token.</summary>
    /// <param name="createdBy">The administrator.</param>
    /// <param name="caFingerprint">The SHA-256 of the site CA.</param>
    /// <param name="withoutWitness">Whether two nodes without a witness are accepted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The token, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result<IssuedJoinToken>> CreateAsync(Guid? createdBy, string caFingerprint, bool withoutWitness, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        var (text, token) = JoinToken.Create(id, caFingerprint);
        var now = time.GetUtcNow();
        var record = new JoinTokenRecord(id, secrets.Seal(Name(id), token.Key), now, now + Validity, createdBy, withoutWitness);
        try
        {
            await tokens.CreateAsync(id.ToString("D"), JsonSerializer.SerializeToUtf8Bytes(record, ClusterJsonContext.Default.JoinTokenRecord), ct)
                .ConfigureAwait(false);
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }

        return new IssuedJoinToken(id, text, record.ExpiresAt);
    }

    /// <summary>Checks that a request was made by somebody who knows a token that can still be used.</summary>
    /// <param name="id">The token id of the request.</param>
    /// <param name="payload">The request as received.</param>
    /// <param name="proof">Its proof.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The token, <c>cluster.join.token_invalid</c>, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result<ProvedJoinToken>> ProveAsync(Guid id, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> proof, CancellationToken ct)
    {
        KvEntry? entry;
        try
        {
            entry = await tokens.GetAsync(id.ToString("D"), ct).ConfigureAwait(false);
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }

        var record = entry is null || entry.Deleted ? null : Decode(entry);
        var key = record is not null && secrets.Open(Name(id), record.SealedKey).TryGetValue(out var opened, out _) ? opened : null;

        // The same work for a token that does not exist.
        using var none = key is null ? SecretValue.Copy(RandomNumberGenerator.GetBytes(32)) : null;
        var proved = (key ?? none!).Use(k => JoinCrypto.Verify(k, id, payload.Span, proof.Span));
        if (proved && key is not null && time.GetUtcNow() < record!.ExpiresAt)
        {
            return new ProvedJoinToken(record, entry!, key);
        }

        key?.Dispose();
        return ClusterErrors.JoinTokenInvalid();
    }

    /// <summary>Uses a token up.</summary>
    /// <param name="token">The token.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success once; then <c>cluster.join.token_invalid</c>, also when it is not known whether it was used up now: <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> UseAsync(ProvedJoinToken token, CancellationToken ct)
    {
        try
        {
            await tokens.DeleteAsync(token.Entry.Key, token.Entry.Revision, ct).ConfigureAwait(false);
            return Result.Success();
        }
        catch (KvConflictException)
        {
            return ClusterErrors.JoinTokenInvalid();
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }
    }

    private static string Name(Guid id) => "token|" + id.ToString("D");

    private static JoinTokenRecord? Decode(KvEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.JoinTokenRecord) is { SealedKey: not null } record ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
