using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Notices;

/// <summary>
/// Hands over what is to be told about the licence (spec LIC §10). What is not taken is tried again: an answer of the portal for a day,
/// the rest as long as it is true. Every node does it; the id of a notice makes one of it.
/// </summary>
internal sealed class LicenceNotifier(IDbContextFactory<LicensingDbContext> dbFactory, ILicenceGate gate, TimeProvider time,
    ILogger<LicenceNotifier> logger, ILicenceNotices? notices = null, LicenceRecords? records = null, LicenceWarnings? warnings = null) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    /// <summary>How long an answer is worth telling.</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromDays(1);

    private readonly HashSet<Guid> _told = [];
    private readonly HashSet<Guid> _failed = [];
    private DateTimeOffset? _forgotten;

    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (notices is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        var behind = records?.Clock.Behind ?? TimeSpan.Zero;
        foreach (var notice in LicenceDue.Of(gate.Status, records?.Clock.Now ?? now).Where(n => !_told.Contains(n.Id)).ToList())
        {
            // People read a date by the clock of the server, which may be behind the time of the licence.
            var told = notice.Kind == LicenceNoticeKind.Grace ? notice with { Until = notice.Until - behind } : notice;
            if (await TrySendAsync(told, ct).ConfigureAwait(false))
            {
                _told.Add(notice.Id);
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var answers = await db.Requests.Where(r => r.TellUntil != null).Select(r => new { r.Id, r.Status, r.TellUntil }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var answer in answers)
        {
            if (answer.TellUntil <= now || KindOf(answer.Status) is not { } kind
                || await TrySendAsync(new LicenceNotice(LicenceDue.IdOf($"answer|{answer.Id:N}"), kind), ct).ConfigureAwait(false))
            {
                await db.Requests.Where(r => r.Id == answer.Id).ExecuteUpdateAsync(set => set.SetProperty(r => r.TellUntil, (DateTimeOffset?)null), ct).ConfigureAwait(false);
            }
        }

        // After the notices: who got one is not warned of the same once more.
        if (warnings is not null)
        {
            await warnings.RunOnceAsync(ct).ConfigureAwait(false);
            if (_forgotten is null || now - _forgotten >= TimeSpan.FromDays(1))
            {
                await warnings.ForgetAsync(ct).ConfigureAwait(false);
                _forgotten = now;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A state that changes is told at once; the first change is the evaluation at the start, once the users are loaded.
        var changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Wake(LicenceStatus status) => changed.Writer.TryWrite(true);
        gate.Changed += Wake;
        try
        {
            while (true)
            {
                using (var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    await Task.WhenAny(changed.Reader.WaitToReadAsync(round.Token).AsTask(), Task.Delay(Tick, time, round.Token)).ConfigureAwait(false);
                    await round.CancelAsync().ConfigureAwait(false);
                }

                stoppingToken.ThrowIfCancellationRequested();
                changed.Reader.TryRead(out _);
                try
                {
                    await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LicensingLog.NoticesFailed(logger, ex);
                }
            }
        }
        finally
        {
            gate.Changed -= Wake;
        }
    }

    private static LicenceNoticeKind? KindOf(string status) => status switch
    {
        LicenceRequests.Issued => LicenceNoticeKind.Issued,
        LicenceRequests.Rejected => LicenceNoticeKind.Rejected,
        LicenceRequests.NeedsCorrection => LicenceNoticeKind.NeedsCorrection,
        LicenceRequests.Refused => LicenceNoticeKind.ImportRefused,
        _ => null,
    };

    // One that cannot be sent does not keep the others from it; the log says so once.
    private async Task<bool> TrySendAsync(LicenceNotice notice, CancellationToken ct)
    {
        Exception? problem = null;
        try
        {
            if (await notices!.SendAsync(notice, ct).ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            problem = ex;
        }

        if (_failed.Add(notice.Id))
        {
            LicensingLog.NoticeNotSent(logger, notice.Kind, problem);
        }

        return false;
    }
}
