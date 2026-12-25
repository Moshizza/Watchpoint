using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>
/// The keys of the pseudonyms: a random one per calendar month of the rows, in the vault. A month's key is destroyed once the month is
/// purged: from then on nobody can find a person by computing the pseudonyms of all known references (spec HIS §12).
/// </summary>
internal sealed class PseudonymKeys(ISecretVault vault)
{
    private const string Prefix = "history.pseudonyms.";
    private const int KeyBytes = 32;

    private static readonly SecretOwner _owner = new("history", null);

    /// <summary>The pseudonyms of references in rows of one month.</summary>
    public async ValueTask<IReadOnlyDictionary<string, string>> ReplaceAsync(DateOnly month, IReadOnlyList<string> references, CancellationToken ct)
    {
        using var key = await GetOrCreateAsync(Name(month), ct).ConfigureAwait(false);
        return key.Use(k => Replace(k, references));
    }

    /// <summary>The pseudonyms of references by one key.</summary>
    public static IReadOnlyDictionary<string, string> Replace(ReadOnlySpan<byte> key, IReadOnlyList<string> references)
    {
        var result = new Dictionary<string, string>(references.Count, StringComparer.Ordinal);
        foreach (var reference in references)
        {
            var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(reference));
            result[reference] = HistoryPersonReferences.PseudonymPrefix + Convert.ToHexStringLower(hash.AsSpan(0, 8));
        }

        return result;
    }

    /// <summary>Destroys the keys of the months that end by <paramref name="before"/>, except those with a day left to purge.</summary>
    public async Task DestroyAsync(DateOnly before, IReadOnlySet<DateOnly> open, CancellationToken ct)
    {
        foreach (var secret in await vault.ListAsync(_owner, ct).ConfigureAwait(false))
        {
            if (secret.Name.StartsWith(Prefix, StringComparison.Ordinal)
                && DateOnly.TryParseExact(secret.Name[Prefix.Length..] + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month)
                && month.AddMonths(1) <= before && !open.Contains(month))
            {
                Ensure(await vault.DeleteAsync(secret.Id, _owner, ct).ConfigureAwait(false));
            }
        }
    }

    private static string Name(DateOnly month) => Prefix + month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static void Ensure(Result result)
    {
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error.Code.Value);
        }
    }

    /// <summary>One node purges at a time, so no two create the key of a month.</summary>
    private async Task<SecretValue> GetOrCreateAsync(string name, CancellationToken ct)
    {
        var known = (await vault.ListAsync(_owner, ct).ConfigureAwait(false)).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (known is null)
        {
            var bytes = RandomNumberGenerator.GetBytes(KeyBytes);
            try
            {
                var created = await vault.CreateAsync(name, SecretKind.Generic, _owner, bytes, null, ct).ConfigureAwait(false);
                return created.IsSuccess ? SecretValue.Copy(bytes) : throw new InvalidOperationException(created.Error.Code.Value);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        var read = await vault.ReadAsync(known.Id, _owner, "pseudonyms", ct).ConfigureAwait(false);
        return read.IsSuccess ? read.Value : throw new InvalidOperationException(read.Error.Code.Value);
    }
}
