using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Renewals;

/// <summary>
/// Tells the administrators of customers and partners 90, 30 and 7 days before a subscription or the support of a site ends (spec LPT §9.2).
/// One e-mail has all the sites that a person is told about. What went out is kept, and what failed is tried again an hour later.
/// </summary>
internal sealed partial class ReminderService(
    IServiceScopeFactory scopes, IMailSender sender, IOptions<PortalOptions> options, PortalMeter meter, TimeProvider time, ILogger<ReminderService> logger) : BackgroundService
{
    // The last days are counted in UTC; nobody needs the e-mail in the middle of the night.
    private const int FirstHour = 6;

    /// <summary>Sends what is due now, in the night nothing, and gives the number of e-mails.</summary>
    public async Task<int> SendAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (now.Hour < FirstHour)
        {
            return 0;
        }

        var today = DateOnly.FromDateTime(now);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var ending = await (
            from licence in db.EndingLicences(today, RenewalQueries.Steps[^1])
            join site in db.Installations on licence.InstallationId equals site.Id
            join customer in db.Organisations on site.CustomerId equals customer.Id
            from user in db.Users
            where (user.OrganisationId == customer.Id || db.PartnerCustomers.Any(p => p.PartnerId == user.OrganisationId && p.CustomerId == customer.Id))
                && user.DisabledAt == null && user.Organisation!.DisabledAt == null && user.RenewalMails && user.Email != null
                && user.Roles.Any(r => r.Role == Roles.CustomerAdmin || r.Role == Roles.PartnerAdmin)
            orderby licence.Until, licence.LicenceId
            select new Line(user.Id, user.Email!, user.Language, licence.LicenceId, licence.Version, licence.Until, site.Name, customer.Name)).ToListAsync(ct);
        var users = ending.Select(l => l.UserId).ToHashSet();
        var sent = (await db.Reminders.AsNoTracking().Where(r => users.Contains(r.UserId)).ToListAsync(ct)).Select(r => (r.LicenceId, r.Version, r.Days, r.UserId)).ToHashSet();

        var mails = 0;
        foreach (var person in ending.Where(l => !sent.Contains((l.LicenceId, l.Version, Step(l, today), l.UserId))).GroupBy(l => l.UserId))
        {
            try
            {
                mails += await RemindAsync(db, [.. person], today, ct) ? 1 : 0;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The type only: the message can hold the address.
                meter.MailNotSent();
                LogFailed(e.GetType().Name);
            }
        }

        return mails;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!string.IsNullOrEmpty(options.Value.Mail.Host))
        {
            try
            {
                await SendAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogFailed(e.GetType().Name); // the database was away; the next hour counts
            }

            await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken);
        }
    }

    // First written down, then sent, then committed: a second portal waits at the same line and finds it there, and when the e-mail fails
    // nothing is written.
    private async Task<bool> RemindAsync(PortalDbContext db, IReadOnlyList<Line> lines, DateOnly today, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var due = new List<Line>();
        foreach (var line in lines)
        {
            var (days, now) = (Step(line, today), time.GetUtcNow());
            if (await db.Database.ExecuteSqlAsync(
                $"INSERT INTO portal.reminders (licence_id, version, days, user_id, sent_at) VALUES ({line.LicenceId}, {line.Version}, {days}, {line.UserId}, {now}) ON CONFLICT DO NOTHING", ct) == 1)
            {
                due.Add(line);
            }
        }

        if (due.Count == 0)
        {
            return false;
        }

        var (subject, body) = MailTexts.For(MailKind.RenewalDue, due[0].Language);
        var sites = string.Join('\n', due.Select(l => string.Create(CultureInfo.InvariantCulture, $"- {l.Until:yyyy-MM-dd}: {l.Site} ({l.Customer})")));
        await sender.SendAsync(new Mail(due[0].Email, subject, body.Replace("{1}", sites, StringComparison.Ordinal).Replace("{0}", options.Value.PublicUrl.TrimEnd('/') + "/", StringComparison.Ordinal)), ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static int Step(Line line, DateOnly today) => RenewalQueries.Steps.First(days => line.Until <= today.AddDays(days));

    [LoggerMessage(6048, LogLevel.Warning, "The reminders before the end of licences were not all sent: {Error}")]
    private partial void LogFailed(string error);

    private sealed record Line(Guid UserId, string Email, string Language, string LicenceId, int Version, DateOnly Until, string Site, string Customer);
}
