using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>
/// Keeps the phones at the relay as they are here (spec PSH §4.3): tells it about new ones, repeats what did not arrive, removes those that are gone, renews the others every week, and
/// looks whether it answers. Any node may do it, and two at once do no harm.
/// </summary>
internal sealed class PushKeeper(PushSite site, PushPhones phones, PushSender sender, IUserDirectory users, NotificationsReady ready, TimeProvider time, ILogger<PushKeeper> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>How often a relay that answered is asked whether it still does.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(5);

    /// <summary>How often a relay that refuses the site is asked again.</summary>
    public static readonly TimeSpan RefusedEvery = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private DateTimeOffset _looked = DateTimeOffset.MinValue;
    private DateTimeOffset _asked = DateTimeOffset.MinValue;

    /// <summary>Something changed: does not wait for the next time.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // It is awake.
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        await phones.RemoveOfFormerUsersAsync(ct).ConfigureAwait(false);
        if (await site.GetAsync(ct).ConfigureAwait(false) is not { } now)
        {
            return;
        }

        if (now.Problem == NotificationErrors.PushUnreachable || time.GetUtcNow() - _looked >= LookEvery)
        {
            _looked = time.GetUtcNow();
            await site.LookAsync(ct).ConfigureAwait(false);
            if (now.Problem == NotificationErrors.PushUnreachable && await site.GetAsync(ct).ConfigureAwait(false) is { Problem: null })
            {
                // It answers again. Whether it refused the site before, only a signed call says.
                await phones.AskWhetherRefusedAsync(ct).ConfigureAwait(false);
            }

            if (await site.GetAsync(ct).ConfigureAwait(false) is not { } then || then.Problem == NotificationErrors.PushUnreachable)
            {
                return;
            }

            now = then;
        }

        if (now.Problem is not (null or NotificationErrors.PushUnreachable))
        {
            // A key that could not be had is a matter of this site: it costs nobody anything to look again.
            if (now.Problem != NotificationErrors.PushNoKey && time.GetUtcNow() - _asked < RefusedEvery)
            {
                return;
            }

            _asked = time.GetUtcNow();
            await phones.TellRemovedAsync(ct).ConfigureAwait(false);
            await phones.AskWhetherRefusedAsync(ct).ConfigureAwait(false);
            if (await site.GetAsync(ct).ConfigureAwait(false) is not { Problem: null })
            {
                return;
            }
        }

        await sender.RepeatAsync(ct).ConfigureAwait(false);
        await phones.TellRemovedAsync(ct).ConfigureAwait(false);
        await phones.RenewAsync(ct).ConfigureAwait(false);
        await phones.TellPendingAsync(ct).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void OnUser(object? sender, UserChangedEventArgs change) => Wake();
        users.Changed += OnUser;
        try
        {
            await ready.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    NotificationsLog.WorkerFailed(logger, ex, "push");
                }

                using var next = new CancellationTokenSource(Every, time);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, next.Token);
                try
                {
                    await _wake.WaitAsync(either.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // The time is over.
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
        finally
        {
            users.Changed -= OnUser;
        }
    }
}
