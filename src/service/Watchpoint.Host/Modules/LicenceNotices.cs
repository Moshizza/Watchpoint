using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Sends notices about the licence to everybody who may manage it (spec LIC §10): enabled people with <c>config.licence</c>, which every
/// administrator has.
/// </summary>
internal sealed class LicenceNotices(INotificationService notifications, IUserDirectory users, IRightsEvaluator rights, TimeProvider time) : ILicenceNotices
{
    private static readonly PermissionCode _permission = PermissionCode.FromTrusted("config.licence");

    public async Task<bool> SendAsync(LicenceNotice notice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var who = Recipients();
        if (who.Count == 0)
        {
            return false;
        }

        var sent = await notifications.SendAsync(Request(notice, who), ct).ConfigureAwait(false);
        return sent.IsSuccess ? true : throw new InvalidOperationException(sent.Error.Code.Value);
    }

    internal static NotificationRequest Request(LicenceNotice notice, IReadOnlyList<RecipientRef> who)
    {
        var answer = notice.Kind is LicenceNoticeKind.Issued or LicenceNoticeKind.Rejected or LicenceNoticeKind.NeedsCorrection or LicenceNoticeKind.ImportRefused;
        var licence = new JsonObject { [Camel(notice.Kind)] = true };
        if (notice.Until is { } until)
        {
            licence["until"] = until;
        }

        if (notice.Problem is { } problem)
        {
            licence["problem"] = new JsonObject { [Camel(problem)] = true };
        }

        return new NotificationRequest(answer ? NotificationKind.LicenceAnswered : NotificationKind.LicenceDue, who, null, null,
            JsonSerializer.SerializeToElement(new JsonObject { ["licence"] = licence }),
            notice.Problem is null ? NotificationPriority.Normal : NotificationPriority.High,
            new NotificationContext(notice.Id, new NotificationIssuer("Licensing")), Id: notice.Id);
    }

    internal static string Camel<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private List<RecipientRef> Recipients()
    {
        var now = time.GetUtcNow();
        List<RecipientRef> who = [];
        string? cursor = null;
        do
        {
            var page = users.Query(new UserQuery(Enabled: true), new PageRequest(PageRequest.MaxLimit, cursor));
            who.AddRange(page.Items.Where(u => u.Kind == UserKind.Person && rights.HasPermission(u.Id, _permission, now)).Select(u => new RecipientRef.User(u.Id)));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return who;
    }
}
