using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>A key that signs the records, with a name that says nothing about it.</summary>
internal sealed record RecordKey(string Id, byte[] Value)
{
    public static RecordKey Of(byte[] value) => new(Convert.ToHexStringLower(HMACSHA256.HashData(value, "watchpoint licence record key"u8)[..8]), value);
}

/// <summary>
/// The key of the records (spec LIC §7.7): one per site, in the vault, with a copy in the bootstrap secrets of each node, so that a node can read its own
/// file without the database, and a vault that was restored gets it back. The bootstrap secrets also hold a copy of the record.
/// </summary>
internal sealed class RecordKeys(ISecretVault vault, IBootstrapSecretStore store)
{
    public const string Name = "Licensing records key";
    public const string LocalKey = "licensing.records-key";
    public const string LocalRecord = "licensing.record";

    private static readonly SecretOwner _owner = new("Licensing", null);

    private RecordKey? _current;

    /// <summary>Gets the key this node has without the database.</summary>
    public RecordKey? Local => _current ?? (Read(LocalKey) is { } value ? RecordKey.Of(value) : null);

    /// <summary>The key with an id; <see langword="null"/> when the site does not have it.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="site">Whether it is the one of the record that the nodes share: then this node signs with it as well.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<RecordKey?> FindAsync(string id, bool site, CancellationToken ct)
    {
        if (_current?.Id == id)
        {
            return _current;
        }

        var found = Read(LocalKey) is { } value && RecordKey.Of(value) is var local && local.Id == id
            ? local
            : (await InVaultAsync(ct).ConfigureAwait(false)).Select(k => k.Key).FirstOrDefault(k => k?.Id == id);
        if (found is not null && (site || _current is null))
        {
            _current = found;
        }

        return found;
    }

    /// <summary>The key to sign with: the one that opened the records, or the one the site has; else a new one.</summary>
    public async Task<RecordKey> CurrentAsync(CancellationToken ct)
    {
        if (_current is not null)
        {
            return _current;
        }

        var key = Local ?? (await InVaultAsync(ct).ConfigureAwait(false)).Select(k => k.Key).FirstOrDefault(k => k is not null);
        if (key is null)
        {
            key = RecordKey.Of(RandomNumberGenerator.GetBytes(32));
            await PutAsync(key, ct).ConfigureAwait(false);
        }

        return _current = key;
    }

    /// <summary>Whether records were signed here before: then it is no new site when there are none.</summary>
    public async Task<bool> WereUsedAsync(CancellationToken ct) =>
        store.Exists(LocalKey) || (await vault.ListAsync(_owner, ct).ConfigureAwait(false)).Any(s => s.Name == Name && s.Version > 1);

    /// <summary>After records were written: both places have the key, and the one in the vault is marked as used by its second version.</summary>
    /// <returns>Whether it is in both.</returns>
    public async Task<bool> KeepAsync(CancellationToken ct)
    {
        var key = _current!;
        var kept = (Read(LocalKey) is { } local && local.AsSpan().SequenceEqual(key.Value)) || store.Write(LocalKey, key.Value).IsSuccess;

        var held = (await InVaultAsync(ct).ConfigureAwait(false)).FirstOrDefault(k => k.Key?.Id == key.Id).Secret;
        if (held is null)
        {
            await PutAsync(key, ct).ConfigureAwait(false);
            held = (await InVaultAsync(ct).ConfigureAwait(false)).FirstOrDefault(k => k.Key?.Id == key.Id).Secret;
        }

        return kept && (held is { Version: > 1 }
            || (held is not null && (await vault.ReplaceAsync(held.Id, _owner, key.Value, null, ct).ConfigureAwait(false)).IsSuccess));
    }

    public SiteRecord? ReadRecord()
    {
        try
        {
            return Read(LocalRecord) is { } bytes ? JsonSerializer.Deserialize(bytes, LicensingJsonContext.Default.SiteRecord) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool WriteRecord(SiteRecord record) =>
        store.Write(LocalRecord, JsonSerializer.SerializeToUtf8Bytes(record, LicensingJsonContext.Default.SiteRecord)).IsSuccess;

    private byte[]? Read(string name)
    {
        if (!store.Read(name).TryGetValue(out var secret, out _))
        {
            return null;
        }

        using (secret)
        {
            return secret.Use(static bytes => bytes.ToArray());
        }
    }

    private async Task PutAsync(RecordKey key, CancellationToken ct)
    {
        var put = await vault.CreateAsync(Name, SecretKind.Generic, _owner, key.Value, null, ct).ConfigureAwait(false);
        if (!put.IsSuccess)
        {
            throw new InvalidOperationException($"The key of the licence records cannot be stored: {put.Error.Code.Value}.");
        }
    }

    private async Task<List<(SecretMetadata Secret, RecordKey? Key)>> InVaultAsync(CancellationToken ct)
    {
        var keys = new List<(SecretMetadata, RecordKey?)>();
        foreach (var secret in (await vault.ListAsync(_owner, ct).ConfigureAwait(false)).Where(s => s.Name == Name).OrderBy(s => s.Id.Value))
        {
            RecordKey? key = null;
            if ((await vault.ReadAsync(secret.Id, _owner, "check the licence records", ct).ConfigureAwait(false)).TryGetValue(out var value, out _))
            {
                using (value)
                {
                    key = RecordKey.Of(value.Use(static bytes => bytes.ToArray()));
                }
            }

            keys.Add((secret, key));
        }

        return keys;
    }
}

/// <summary>A text with its signature (HMAC-SHA256) for one purpose: the record of the site, or the file of one node.</summary>
internal sealed record SignedText(string Key, string Text, string Signature)
{
    public static SignedText Sign(RecordKey key, string purpose, string text) => new(key.Id, text, Convert.ToBase64String(Mac(key, purpose, text)));

    public bool Verifies(RecordKey key, string purpose)
    {
        Span<byte> signature = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return Convert.TryFromBase64String(Signature, signature, out var length) && length == signature.Length
            && CryptographicOperations.FixedTimeEquals(Mac(key, purpose, Text), signature);
    }

    private static byte[] Mac(RecordKey key, string purpose, string text) => HMACSHA256.HashData(key.Value, Encoding.UTF8.GetBytes(purpose + "\n" + text));
}
