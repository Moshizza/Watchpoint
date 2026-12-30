using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Tells who scheduled a publish that it did not take place (spec CFG §8), as a notification.</summary>
/// <remarks>Notifications have object types of their own to publish, so they are asked for when there is something to say;
/// a node without them, or without users, says it on the draft alone.</remarks>
internal sealed class ConfigurationNotices(IServiceProvider services) : IConfigNotices
{
    public async ValueTask ScheduledPublishFailedAsync(Draft draft, UserId who, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (services.GetService<INotificationService>() is not { } notifications)
        {
            return;
        }

        var language = services.GetService<IUserDirectory>()?.Get(who).TryGetValue(out var user, out _) == true ? user.Language : null;
        var sent = await notifications.SendAsync(Request(draft, who, language), ct).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            throw new InvalidOperationException(sent.Error.Code.Value);
        }
    }

    internal static NotificationRequest Request(Draft draft, UserId who, string? language)
    {
        // One message for each time it failed, however often it is asked for.
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"config.publish_failed|{draft.Id.Value:N}|{draft.Version}")).AsSpan(0, 16));
        var model = new JsonObject { ["draft"] = new JsonObject { ["name"] = draft.Name.Resolve(language ?? "en") } };
        return new NotificationRequest(NotificationKind.PublishFailed, [new RecipientRef.User(who)], null, null, JsonSerializer.SerializeToElement(model),
            NotificationPriority.Normal, new NotificationContext(draft.Id.Value, new NotificationIssuer("Configuration")), Id: id);
    }
}
