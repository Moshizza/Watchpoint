using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>What one user may see and do, as far as a plan asks. The plan decides no right: every answer comes from rights (RGT).</summary>
internal interface ISight
{
    /// <summary>Whether the device is among those the user sees (<c>operate.devices.view</c>).</summary>
    bool Sees(DeviceId device);

    /// <summary>Whether the user sees the location: some device of it.</summary>
    bool SeesLocation(LocationId location);

    /// <summary>Whether the user sees the whole of the location; for no location, the whole site.</summary>
    bool Covers(LocationId? location);

    bool MayCommand(DeviceId device, string command);

    bool MayRunAutomations();

    /// <summary>Whether the user looks at plans at all: sees some devices, or some plan configuration.</summary>
    bool Browses();

    /// <summary>Whether the user's configuration right over plans holds for the location; for none, for the site.</summary>
    bool Configures(LocationId? location, bool change);

    /// <summary>Whether an editor of plans knows of the device: they see it, or their right to change plans covers it.</summary>
    bool KnowsAsEditor(DeviceId device);

    /// <summary>As <see cref="KnowsAsEditor"/>, for a location.</summary>
    bool KnowsLocationAsEditor(LocationId location);
}

/// <summary>The sight of a user.</summary>
internal interface ISights
{
    ISight Of(UserId user, ClientKind? client = null, bool administrator = false);
}

internal sealed class RightsSights(IRightsEvaluator evaluator, TimeProvider time) : ISights
{
    public ISight Of(UserId user, ClientKind? client = null, bool administrator = false) =>
        administrator ? Everything.Instance : new Sight(evaluator, user, client, time.GetUtcNow());

    /// <summary>Administrators.</summary>
    private sealed class Everything : ISight
    {
        public static Everything Instance { get; } = new();

        public bool Sees(DeviceId device) => true;

        public bool SeesLocation(LocationId location) => true;

        public bool Covers(LocationId? location) => true;

        public bool MayCommand(DeviceId device, string command) => true;

        public bool MayRunAutomations() => true;

        public bool Browses() => true;

        public bool Configures(LocationId? location, bool change) => true;

        public bool KnowsAsEditor(DeviceId device) => true;

        public bool KnowsLocationAsEditor(LocationId location) => true;
    }

    /// <summary>One moment's answers: the visible devices are read once, the rest is asked once.</summary>
    private sealed class Sight(IRightsEvaluator evaluator, UserId user, ClientKind? client, DateTimeOffset now) : ISight
    {
        private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");
        private static readonly PermissionCode _configure = PermissionCode.FromTrusted("config.synoptics.view");
        private static readonly PermissionCode _change = PermissionCode.FromTrusted("config.synoptics.edit");
        private static readonly PermissionCode _run = PermissionCode.FromTrusted("automations.run");

        private readonly Dictionary<LocationId, bool> _locations = [];
        private IVisibleScope? _devices;

        private IVisibleScope Devices => _devices ??= evaluator.GetVisibleScope(user, _view, now);

        public bool Sees(DeviceId device) => Devices.Everything || Devices.ContainsDevice(device);

        public bool SeesLocation(LocationId location)
        {
            if (!_locations.TryGetValue(location, out var seen))
            {
                seen = _locations[location] = Allowed(_view, new AuthorizationTarget.Location(location));
            }

            return seen;
        }

        public bool Covers(LocationId? location) => Allowed(_view, Whole(location));

        public bool MayCommand(DeviceId device, string command) => Allowed(PermissionCode.FromTrusted("commands." + command), new AuthorizationTarget.Device(device));

        public bool MayRunAutomations() => evaluator.HasPermission(user, _run, now);

        public bool Browses() => evaluator.HasPermission(user, _view, now) || evaluator.HasPermission(user, _configure, now);

        public bool Configures(LocationId? location, bool change) => Allowed(change ? _change : _configure, Whole(location));

        public bool KnowsAsEditor(DeviceId device) => Sees(device) || Allowed(_change, new AuthorizationTarget.Device(device));

        public bool KnowsLocationAsEditor(LocationId location) => SeesLocation(location) || Allowed(_change, new AuthorizationTarget.Location(location));

        private static AuthorizationTarget Whole(LocationId? location) =>
            location is { } at ? new AuthorizationTarget.WholeLocation(at) : new AuthorizationTarget.System();

        private bool Allowed(PermissionCode permission, AuthorizationTarget target) => evaluator.Authorize(user, permission, target, now, client).Allowed;
    }
}
