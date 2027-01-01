using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Commands.Internal.Verification;

/// <summary>The current value of a device property, as the state module has it (CMD §9: checked at success time).</summary>
internal interface ICommandStateView
{
    WpValue? Current(DeviceId device, PropertyPath property);

    /// <summary>A value as the record of a command keeps it: without personal data, because everybody who sees the command reads it (spec MOD §4.4).</summary>
    WpValue ToRecord(DeviceId device, PropertyPath property, WpValue value);
}

/// <summary>The state module's live store (STA applies a batch before the commands subscriber, order 100 &lt; 200).</summary>
internal sealed class StateReaderView(IStateReader state, PersonalData personal) : ICommandStateView
{
    public WpValue? Current(DeviceId device, PropertyPath property) =>
        state.Get(device.Value).TryGetValue(out var found, out _) && found.Properties.TryGetValue(property, out var value) ? value.Value : null;

    public WpValue ToRecord(DeviceId device, PropertyPath property, WpValue value) =>
        personal.Remove(state.Get(device.Value).TryGetValue(out var found, out _) ? found.Type : null, property, value);
}

/// <summary>Without a state module, no current value is known: effects are seen only through property records.</summary>
internal sealed class NoStateView(PersonalData personal) : ICommandStateView
{
    public WpValue? Current(DeviceId device, PropertyPath property) => null;

    public WpValue ToRecord(DeviceId device, PropertyPath property, WpValue value) => personal.Remove(null, property, value);
}

/// <summary>
/// The verification watchers of the commands with an expected effect (spec CMD §9), per partition. Used only on the worker of each
/// partition. A watcher starts when its command is dispatched, because the effect can come and go before a slow system answers; it
/// has a deadline once the command succeeded. It ends when the command is verified, unverified or leaves the store.
/// </summary>
internal sealed class Verifier
{
    /// <summary>The window when the expected effect has no <c>within</c>.</summary>
    public static readonly TimeSpan DefaultWithin = TimeSpan.FromSeconds(10);

    private readonly Dictionary<DeviceId, List<Watch>>[] _byDevice =
        [.. Enumerable.Range(0, Pipeline.Contracts.Partitioning.PartitionCount).Select(_ => new Dictionary<DeviceId, List<Watch>>())];

    /// <summary>The watchers of a partition.</summary>
    public int Count(int partition) => _byDevice[partition].Values.Sum(w => w.Count);

    /// <summary>Starts watching a dispatched command: its effect is noted, not yet reported. An earlier attempt is forgotten.</summary>
    public void Dispatched(int partition, Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Verification is { } effect)
        {
            Add(partition, command, effect);
        }
    }

    /// <summary>A watched command succeeded: deadline = success + <c>within</c>. Keeps what was seen since the dispatch.</summary>
    public Watch? Succeeded(int partition, Command command, DateTimeOffset succeededAt)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Verification is not { } effect)
        {
            return null;
        }

        var watch = _byDevice[partition].GetValueOrDefault(command.Target)?.Find(w => w.Id == command.Id) ?? Add(partition, command, effect);
        watch.SucceededAt = succeededAt;
        return watch;
    }

    private Watch Add(int partition, Command command, ExpectedEffect effect)
    {
        Remove(partition, command.Id, command.Target);
        var watch = new Watch(command.Id, command.Target, effect);
        var devices = _byDevice[partition];
        if (!devices.TryGetValue(command.Target, out var watches))
        {
            devices[command.Target] = watches = [];
        }

        watches.Add(watch);
        return watch;
    }

    public void Remove(int partition, CommandId id, DeviceId device)
    {
        var devices = _byDevice[partition];
        if (devices.TryGetValue(device, out var watches) && watches.RemoveAll(w => w.Id == id) > 0 && watches.Count == 0)
        {
            devices.Remove(device);
        }
    }

    public bool Watches(int partition, DeviceId device) => _byDevice[partition].ContainsKey(device);

    /// <summary>
    /// Notes <paramref name="value"/> of <paramref name="property"/> on the watchers of <paramref name="device"/> that it satisfies.
    /// </summary>
    /// <returns>Those whose command has succeeded.</returns>
    public List<Watch> See(int partition, DeviceId device, string property, WpValue? value)
    {
        var devices = _byDevice[partition];
        if (!devices.TryGetValue(device, out var watches))
        {
            return [];
        }

        var matched = watches.Where(w => w.Effect.Property.Value == property && Matches(w.Effect, value)).ToList();
        matched.ForEach(w => w.Seen = value);
        return matched.FindAll(w => w.SucceededAt is not null);
    }

    /// <summary>The watchers past their deadline; they are removed.</summary>
    public List<Watch> TakeExpired(int partition, DateTimeOffset now)
    {
        var expired = _byDevice[partition].Values.SelectMany(w => w).Where(w => w.Deadline <= now).ToList();
        foreach (var watch in expired)
        {
            Remove(partition, watch.Id, watch.Device);
        }

        return expired;
    }

    /// <summary>The watchers of the succeeded commands of a partition (a copy).</summary>
    public List<Watch> OfSucceeded(int partition) => [.. _byDevice[partition].Values.SelectMany(w => w).Where(w => w.SucceededAt is not null)];

    /// <summary>Whether a value satisfies an expected effect: <c>equals</c> and/or <c>in</c>.</summary>
    public static bool Matches(ExpectedEffect effect, WpValue? value)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (value is not { } actual)
        {
            return false;
        }

        if (effect.EqualsValue is { } expected && !expected.Equals(actual))
        {
            return false;
        }

        if (effect.In is { } allowed && !allowed.Contains(actual))
        {
            return false;
        }

        return effect.EqualsValue is not null || effect.In is not null;
    }

    /// <summary>One watched command.</summary>
    /// <param name="id">The command.</param>
    /// <param name="device">The target.</param>
    /// <param name="effect">The expected effect.</param>
    internal sealed class Watch(CommandId id, DeviceId device, ExpectedEffect effect)
    {
        public CommandId Id => id;

        public DeviceId Device => device;

        public ExpectedEffect Effect => effect;

        /// <summary>When the command succeeded; <see langword="null"/> while the system has not answered.</summary>
        public DateTimeOffset? SucceededAt { get; set; }

        /// <summary>When the command is unverified; <see langword="null"/> while the system has not answered.</summary>
        public DateTimeOffset? Deadline => SucceededAt + (effect.Within ?? DefaultWithin);

        /// <summary>The last matching value reported since the dispatch.</summary>
        public WpValue? Seen { get; set; }
    }
}
