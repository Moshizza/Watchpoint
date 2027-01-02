using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Tokens;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Push;

/// <summary>Hands the messages of a site over to Apple and Google (spec PSH §3.6). No message is stored, and none of its parts is in the log.</summary>
internal sealed partial class PushService(
    RelayDbContext db, RelayKeys keys, RequestSignatures signatures, Quotas quotas, IEnumerable<IPushProvider> providers, RelayMeter meter, IOptions<RelayOptions> options, TimeProvider time, ILogger<PushService> logger)
{
    private const int AtOnce = 50;

    public async Task<Outcome<PushAnswers>> PushAsync(HttpContext http, CancellationToken ct)
    {
        var (sender, refusal) = await signatures.FromSiteAsync(http, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (sender.Request.Read<PushRequest>() is not { Messages: { Count: > 0 and <= PushMessage.MostAtOnce } messages } || !messages.All(m => m?.IsValid == true))
        {
            return Problems.Invalid;
        }

        var site = sender.Site.Id;
        var ids = messages.Select(m => TokenService.Hash(m.RelayToken)).ToArray();
        var phones = await PhonesAsync(site, ids, ct);
        var answers = new PushAnswer?[messages.Count];
        for (var i = 0; i < answers.Length; i++)
        {
            answers[i] = messages[i].Encrypted?.Length > PushMessage.LongestEncrypted ? new PushAnswer(PushResult.TooLong)
                : phones.ContainsKey(ids[i]) ? null : new PushAnswer(PushResult.UnknownToken);
        }

        // Only what can be sent counts, the most urgent first.
        var open = Enumerable.Range(0, answers.Length).Where(i => answers[i] is null).OrderBy(i => messages[i].Priority).ToList();
        var critical = open.Count(i => messages[i].Priority == PushPriority.Critical);
        var granted = await quotas.TakeAsync(site, critical, open.Count - critical, ct);
        foreach (var i in open.Take(critical).Skip(granted.Critical).Concat(open.Skip(critical + granted.Others)))
        {
            answers[i] = new PushAnswer(PushResult.Throttled, "relay.quota");
        }

        // One provider that does not answer must not hold up the other one.
        var gone = new ConcurrentBag<byte[]>();
        await Task.WhenAll(open.Where(i => answers[i] is null).GroupBy(i => phones[ids[i]].Platform).ToList().Select(group => SendAllAsync(group.Key, [.. group], async (provider, i, limit) =>
        {
            var phone = phones[ids[i]];
            var device = Encoding.UTF8.GetString(keys.Decrypt(phone.Encrypted, phone.Id));
            answers[i] = await SendAsync(provider, new Delivery(messages[i], site, device, phone.App, GeneralTexts.Of(messages[i].Kind, messages[i].Priority, phone.Language), phone.CreatedAt), limit, ct);
            if (answers[i]!.Result == PushResult.InvalidToken)
            {
                gone.Add(phone.Id);
            }
        }, ct)));

        if (!gone.IsEmpty)
        {
            var removed = gone.ToArray();
            LogGone(await db.Tokens.Where(t => t.SiteId == site && removed.Contains(t.Id)).ExecuteDeleteAsync(CancellationToken.None), site);
        }

        for (var i = 0; i < answers.Length; i++)
        {
            meter.Answered(phones.TryGetValue(ids[i], out var phone) ? phone.Platform : null, messages[i].Priority, answers[i]!.Result);
        }

        LogPushed(site, answers.Count(a => a!.Result == PushResult.Sent), answers.Length);
        foreach (var reason in answers.Where(a => a!.Reason is not null && a.Result != PushResult.InvalidToken).GroupBy(a => a!.Reason!))
        {
            LogNotSent(site, reason.Count(), reason.Key);
        }

        return new PushAnswers(answers!);
    }

    // With a key that is not ours the token cannot be read: the same as unknown.
    private async Task<Dictionary<byte[], PhoneToken>> PhonesAsync(Guid site, byte[][] ids, CancellationToken ct)
    {
        var key = keys.Id;
        var found = await db.Tokens.AsNoTracking().Where(t => t.SiteId == site && t.KeyId == key && ids.Contains(t.Id)).ToListAsync(ct);
        return found.ToDictionary(t => t.Id, ByteArrays.Instance);
    }

    private async Task SendAllAsync(PushPlatform platform, int[] which, Func<IPushProvider, int, CancellationToken, Task> send, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(options.Value.CallTimeout, time);
        var provider = providers.Single(p => p.Platform == platform);
        await Parallel.ForEachAsync(which, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (i, _) => await send(provider, i, limit.Token));
    }

    // The node gets an answer for every message, whatever happened to it.
    private async Task<PushAnswer> SendAsync(IPushProvider provider, Delivery delivery, CancellationToken limit, CancellationToken ct)
    {
        var name = provider.Platform == PushPlatform.Apns ? "apns" : "fcm";
        using var message = new CancellationTokenSource(options.Value.MessageTimeout, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit, message.Token);
        var start = Stopwatch.GetTimestamp();
        try
        {
            return await provider.SendAsync(delivery, either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PushAnswer(PushResult.Error, $"{name}.noAnswer");
        }
        catch (NoProviderTokenException)
        {
            return new PushAnswer(PushResult.Error, $"{name}.noToken");
        }
#pragma warning disable CA1031 // One message that fails must not take the answers of the others with it. Its text is not logged: it may have the address.
        catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return new PushAnswer(PushResult.Error, $"{name}.unreachable");
        }
        finally
        {
            meter.Took(provider.Platform, Stopwatch.GetElapsedTime(start));
        }
    }

    [LoggerMessage(6120, LogLevel.Information, "Site {SiteId}: {Sent} of {Count} messages handed over")]
    private partial void LogPushed(Guid siteId, int sent, int count);

    [LoggerMessage(6121, LogLevel.Warning, "Site {SiteId}: {Count} messages not sent, {Reason}")]
    private partial void LogNotSent(Guid siteId, int count, string reason);

    [LoggerMessage(6122, LogLevel.Information, "{Count} phones of site {SiteId} are gone, say Apple or Google")]
    private partial void LogGone(int count, Guid siteId);
}
