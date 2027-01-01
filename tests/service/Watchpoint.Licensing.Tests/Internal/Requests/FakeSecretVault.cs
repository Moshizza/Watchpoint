using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Licensing.Tests.Internal.Requests;

/// <summary>A vault in memory, shared by the nodes of a test as the database is.</summary>
internal sealed class FakeSecretVault : ISecretVault
{
    public ConcurrentDictionary<SecretId, (SecretOwner Owner, byte[] Value, string Name, int Version)> Secrets { get; } = new();

    /// <summary>The code every read answers with, when set.</summary>
    public string? ReadFailure { get; set; }

    /// <summary>Runs after a secret is created, for what another node does meanwhile.</summary>
    public Func<Task>? AfterCreate { get; set; }

    public async Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value,
        DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.From(Guid.CreateVersion7());
        Secrets[id] = (owner, value.ToArray(), name, 1);
        if (AfterCreate is { } hook)
        {
            AfterCreate = null;
            await hook().ConfigureAwait(false);
        }

        return id;
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult<Result<SecretValue>>(ReadFailure is { } code ? Error.Create(ErrorKind.Unprocessable, code)
            : Secrets.TryGetValue(id, out var secret) && secret.Owner == caller ? SecretValue.Copy(secret.Value)
            : Error.Create(ErrorKind.NotFound, "secrets.not_found"));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        Secrets.TryRemove(id, out _);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var before = Secrets[id];
        Secrets[id] = before with { Value = value.ToArray(), Version = before.Version + 1 };
        return Task.FromResult(Result.Success());
    }

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) => Task.FromResult<IReadOnlyList<SecretMetadata>>(
        [.. Secrets.Where(s => owner is null || s.Value.Owner == owner).Select(s => new SecretMetadata(s.Key, s.Value.Name, SecretKind.Generic, s.Value.Owner, default, default, null, null, s.Value.Version))]);

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The bootstrap secrets of one node, in memory.</summary>
internal sealed class FakeBootstrapStore : IBootstrapSecretStore
{
    public ConcurrentDictionary<string, byte[]> Values { get; } = new();

    public Result<SecretValue> Read(string name) => Values.TryGetValue(name, out var value) ? SecretValue.Copy(value) : Error.Create(ErrorKind.NotFound, "secrets.not_found");

    public Result Write(string name, ReadOnlySpan<byte> value)
    {
        Values[name] = value.ToArray();
        return Result.Success();
    }

    public bool Exists(string name) => Values.ContainsKey(name);
}
