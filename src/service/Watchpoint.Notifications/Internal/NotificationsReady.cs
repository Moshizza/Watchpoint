namespace Watchpoint.Notifications.Internal;

/// <summary>
/// Set by <see cref="NotificationsModule.LoadAsync"/> once the schema is migrated and the configuration loaded: the module's background
/// services wait for it, so nothing touches the database while the host is still starting (storage not ready, migrations pending).
/// </summary>
internal sealed class NotificationsReady
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Set() => _ready.TrySetResult();

    public Task WaitAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);
}
