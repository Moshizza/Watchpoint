using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Tokens;

internal sealed record TokenRequest(PushPlatform Platform, string DeviceToken, string AppBundle, string? Language = null);

internal sealed record TokenAnswer(string RelayToken);

/// <summary>Never in an address: proxies write those down.</summary>
internal sealed record TokensRequest(IReadOnlyList<string> RelayTokens);

/// <summary>The relay tokens that the site has to register again.</summary>
internal sealed record RenewAnswer(IReadOnlyList<string> Unknown);

/// <summary>Exchanges the token of a phone for a relay token, which works for that one site only (spec PSH §3.3).</summary>
internal sealed partial class TokenService(RelayDbContext db, RelayKeys keys, RequestSignatures signatures, IOptions<RelayOptions> options, TimeProvider time, ILogger<TokenService> logger)
{
    public const int TokenBytes = 32;

    /// <summary>The most tokens in one request.</summary>
    public const int MostAtOnce = 500;

    /// <summary>A token that its site did not renew for so long is removed: a site renews its own every week.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    private static readonly string[] _languages = ["en", "fr", "ar"];

    public async Task<Outcome<TokenAnswer>> AddAsync(HttpContext http, CancellationToken ct)
    {
        var (sender, refusal) = await signatures.FromSiteAsync(http, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var site = sender.Site.Id;
        if (sender.Request.Read<TokenRequest>() is not { } request || DeviceToken(request) is not { } device
            || !options.Value.Apps.Contains(request.AppBundle, StringComparer.Ordinal) || !_languages.Contains(request.Language ?? "en", StringComparer.Ordinal))
        {
            return Problems.Invalid;
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        var id = Hash(token);
        var now = time.GetUtcNow();
        var key = keys.Id;
        var lookup = keys.Lookup(Encoding.UTF8.GetBytes($"{request.Platform}\n{request.AppBundle}\n{device}"));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6101, hashtext({site.ToString()}))", ct);

        // A phone has one relay token at a site. The one before is good for nothing from now on, also when its answer never arrived.
        await db.Tokens.Where(t => t.SiteId == site && t.Lookup == lookup).ExecuteDeleteAsync(ct);
        if (await db.Tokens.CountAsync(t => t.SiteId == site && t.KeyId == key, ct) >= options.Value.TokensPerSite)
        {
            return Problems.TooManyTokens;
        }

        db.Tokens.Add(new PhoneToken
        {
            Id = id,
            SiteId = site,
            Platform = request.Platform,
            App = request.AppBundle,
            Language = request.Language ?? "en",
            Lookup = lookup,
            Encrypted = keys.Encrypt(Encoding.UTF8.GetBytes(device), id),
            KeyId = key,
            CreatedAt = now,
            UsedAt = now,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        LogAdded(ShortName(id), site);
        return new TokenAnswer(token);
    }

    /// <summary>Says that the site still has these phones, also when they got no message for long.</summary>
    public async Task<Outcome<RenewAnswer>> RenewAsync(HttpContext http, CancellationToken ct)
    {
        var (sender, refusal) = await signatures.FromSiteAsync(http, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (Tokens(sender.Request) is not { } tokens)
        {
            return Problems.Invalid;
        }

        // A phone whose token cannot be read any more is unknown too: its site registers it again.
        var (site, now, key) = (sender.Site.Id, time.GetUtcNow(), keys.Id);
        var ids = tokens.Distinct(StringComparer.Ordinal).ToDictionary(Hash, token => token, ByteArrays.Instance);
        var asked = ids.Keys.ToArray();
        var found = db.Tokens.Where(t => t.SiteId == site && t.KeyId == key && asked.Contains(t.Id));
        var known = await found.Select(t => t.Id).ToListAsync(ct);
        await found.ExecuteUpdateAsync(set => set.SetProperty(t => t.UsedAt, now), ct);
        return new RenewAnswer([.. ids.Where(pair => !known.Contains(pair.Key, ByteArrays.Instance)).Select(pair => pair.Value)]);
    }

    /// <summary>Removes relay tokens. One that the site does not have is gone already: the answer is the same.</summary>
    public async Task<Outcome<None>> RemoveAsync(HttpContext http, CancellationToken ct)
    {
        // A person who is deleted must leave the relay, whatever became of the site.
        var (sender, refusal) = await signatures.FromSiteAsync(http, ct, alsoDisabled: true);
        if (refusal is not null)
        {
            return refusal;
        }

        if (Tokens(sender.Request) is not { } tokens)
        {
            return Problems.Invalid;
        }

        var (site, ids) = (sender.Site.Id, tokens.Select(Hash).ToArray());
        LogRemoved(await db.Tokens.Where(t => t.SiteId == site && ids.Contains(t.Id)).ExecuteDeleteAsync(ct), site);
        return default(None);
    }

    /// <summary>The token is random and long, so a plain hash is enough.</summary>
    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>What the log calls a token.</summary>
    public static string ShortName(byte[] id) => Convert.ToHexStringLower(id.AsSpan(0, 4));

    private static IReadOnlyList<string>? Tokens(ReceivedRequest request) =>
        request.Read<TokensRequest>() is { RelayTokens: { Count: > 0 and <= MostAtOnce } tokens } && !tokens.Contains(null!) ? tokens : null;

    private static string? DeviceToken(TokenRequest request) => request.Platform switch
    {
        PushPlatform.Apns => AppleToken().IsMatch(request.DeviceToken) ? request.DeviceToken.ToLowerInvariant() : null,
        _ => GoogleToken().IsMatch(request.DeviceToken) ? request.DeviceToken : null,
    };

    // It becomes a part of the address at Apple, so nothing but hex. Its length may change, says Apple.
    [GeneratedRegex(@"\A(?:[0-9a-fA-F]{2}){32,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppleToken();

    [GeneratedRegex(@"\A[0-9A-Za-z_:\-]{20,4096}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleToken();

    [LoggerMessage(6102, LogLevel.Information, "Phone {Token} of site {SiteId} registered")]
    private partial void LogAdded(string token, Guid siteId);

    [LoggerMessage(6103, LogLevel.Information, "{Count} phones of site {SiteId} removed")]
    private partial void LogRemoved(int count, Guid siteId);
}

/// <summary>Compares hashes by what is in them.</summary>
internal sealed class ByteArrays : IEqualityComparer<byte[]>
{
    public static readonly ByteArrays Instance = new();

    public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

    public int GetHashCode(byte[] obj) => BitConverter.ToInt32(obj);
}
