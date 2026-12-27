using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Renewals;

namespace Watchpoint.Portal.Web;

internal static class ReportEndpoints
{
    public static void MapReports(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api/v1");
        api.MapGet("reports", (ReportService reports, CancellationToken ct) => reports.ReportAsync(ct)).Needs(Permission.ReadReports).Answers<ReportView>("getReport");
        api.MapGet("reports/renewals", async (int? days, string? after, ReportService reports, CancellationToken ct) =>
            days is null or (>= 0 and <= 366) ? Results.Ok(await reports.RenewalsAsync(days ?? RenewalQueries.Steps[^1], after, ct)) : Problems.Invalid.ToResult())
            .Needs(Permission.ReadReports).Answers<IReadOnlyList<RenewalRow>>("listRenewals");

        // Of the person who asks. The staff gets no such e-mails.
        api.MapGet("notifications", async (Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.NotificationsAsync(actor, ct)).ToResult()).Needs(Permission.ReadSites).Answers<NotificationSettings>("getNotifications");
        api.MapPut("notifications", async (NotificationSettings request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.SetNotificationsAsync(actor, request, ct)).ToResult()).Needs(Permission.ReadSites).AnswersNothing("setNotifications");
    }
}
