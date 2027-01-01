using System.Collections.Concurrent;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>A vault in memory that gives a secret only to its owner, as the real one.</summary>
internal sealed class FakeVault : ISecretVault
{
    public ConcurrentDictionary<SecretId, (SecretOwner Owner, string Value)> Secrets { get; } = new();

    public SecretId Put(SecretOwner owner, string value)
    {
        var id = SecretId.New();
        Secrets[id] = (owner, value);
        return id;
    }

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
        Task.FromResult<Result<SecretId>>(Put(owner, Encoding.UTF8.GetString(value.Span)));

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) => Task.FromResult(
        !Secrets.TryGetValue(id, out var secret) ? (Result<SecretValue>)SecretsErrors.NotFound(id.ToString()) : secret.Owner != caller ? SecretsErrors.AccessDenied(id) : SecretValue.Copy(Encoding.UTF8.GetBytes(secret.Value)));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct) =>
        Task.FromResult(Secrets.TryGetValue(id, out var secret) && secret.Owner == caller && Secrets.TryRemove(id, out _) ? Result.Success() : Result.Failure(SecretsErrors.NotFound(id.ToString())));

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) =>
        Task.FromResult(Secrets.TryGetValue(id, out var secret) ? Metadata(id, secret.Owner) : (Result<SecretMetadata>)SecretsErrors.NotFound(id.ToString()));

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SecretMetadata>>([.. Secrets.Where(s => s.Value.Owner == owner).Select(s => Metadata(s.Key, s.Value.Owner))]);

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();

    private static SecretMetadata Metadata(SecretId id, SecretOwner owner) => new(id, "secret", SecretKind.ApiKey, owner, default, default, null, null, 1);
}
