using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Messages of scripts to people (SCR §7 <c>notify</c>): only to users, groups, contacts and rosters of the site, never to an address, and never before those of an alarm (NOT §7, §11).</summary>
internal sealed class NotifyArea(INotificationService notifications, INotificationReach reach, TimeProvider time, ILogger<NotifyArea> logger) : IScriptApiArea
{
    /// <summary>The notifications a script may send in a minute.</summary>
    public const int PerMinute = 10;

    private static readonly PermissionCode _send = PermissionCode.FromTrusted("notifications.send.script");

    private static readonly (string Member, RecipientType Type)[] _to =
        [("users", RecipientType.User), ("groups", RecipientType.Group), ("contacts", RecipientType.Contact), ("rosters", RecipientType.Roster)];

    private readonly CallRates _rates = new(time, PerMinute / 60.0, PerMinute);

    public IReadOnlyList<ScriptApiMethod> Methods => [new("notify.send", SendAsync, Cost: 10)];

    private async Task<Result<string>> SendAsync(ScriptCall call, CancellationToken ct)
    {
        // First: who may not send learns no names either.
        if (!await call.Identity.HasPermissionAsync(_send, ct).ConfigureAwait(false))
        {
            return Error.Forbidden(ScriptErrors.ApiForbidden, ("permission", _send.Value));
        }

        var message = call.Arguments[0];
        var to = message.GetProperty("to");
        HashSet<RecipientRef> recipients = [];
        foreach (var (type, name) in _to.Where(t => to.TryGetProperty(t.Member, out _)).SelectMany(t => to.GetProperty(t.Member).EnumerateArray().Select(n => (t.Type, n.GetString()!))))
        {
            var found = name.Length == 0 ? [] : await reach.FindAsync(type, name, ct).ConfigureAwait(false);
            if (found.Count != 1)
            {
                return found.Count == 0 ? SiteNames.NotFound(name) : SiteNames.Ambiguous(name);
            }

            recipients.Add(found[0]);
        }

        if (recipients.Count == 0)
        {
            return Error.Validation(ScriptErrors.ApiInvalidArguments, [CommonErrors.RequiredAt("/0/to")]);
        }

        // Only what is sent counts.
        if (!_rates.Begin(call.Call.ScriptId, 1, int.MaxValue).TryGetValue(out var running, out _))
        {
            if (_rates.Tells(call.Call.ScriptId))
            {
                ScriptingLog.LimitBreached(logger, call.Call.ScriptKey, ScriptErrors.LimitNotifications);
            }

            return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitNotifications, ("max", PerMinute));
        }

        using (running)
        {
            var sent = await notifications.SendAsync(new NotificationRequest(
                NotificationKind.ScriptMessage,
                [.. recipients],
                message.TryGetProperty("channels", out var channels) && channels.GetArrayLength() > 0
                    ? [.. channels.EnumerateArray().Select(c => Enum.Parse<ChannelKind>(c.GetString()!, ignoreCase: true)).Distinct()] : null,
                null,
                JsonSerializer.SerializeToElement(new { message = new { subject = message.GetProperty("subject").GetString(), text = message.GetProperty("body").GetString() } }),
                message.TryGetProperty("priority", out var priority) ? Enum.Parse<NotificationPriority>(priority.GetString()!, ignoreCase: true) : NotificationPriority.Normal,
                new NotificationContext(call.Call.Run?.Id.Value ?? Guid.CreateVersion7(), new NotificationIssuer("Scripting", call.Identity.UserId, Configured: false))), ct).ConfigureAwait(false);
            if (!sent.TryGetValue(out var ticket, out var error))
            {
                return error;
            }

            // Held back by quiet hours or maintenance is not the same as nobody.
            return ticket.Messages + ticket.Suppressed > 0 ? "null" : Error.Create(ErrorKind.Unprocessable, ScriptErrors.NotifyNobody);
        }
    }
}
