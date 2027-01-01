using System.Security.Cryptography;
using System.Text;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Sdk;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Cameras;

/// <summary>
/// IP cameras that are not behind a video management system (spec C-RTSP): over ONVIF, or with RTSP only. Each camera of the settings is a
/// device with a supervision of its own.
/// </summary>
[Connector("cameras.server")]
public sealed partial class CamerasConnector : ConnectorBase, IStateRefresh
{
    /// <summary>The native id of the only server of a connection.</summary>
    public const string ServerNativeId = "cameras";

    internal const string CameraType = "video.camera";
    internal const string TypeVersion = "1.0.0";
    internal const string InventoryHashKey = "inventory.hash";
    internal const int TestLimit = 5;

    /// <summary>How long changes of the inventory are gathered before one report.</summary>
    internal static readonly TimeSpan InventoryDebounce = TimeSpan.FromSeconds(2);

    /// <summary>In which time the first rounds of all cameras begin, if the interval is not shorter.</summary>
    internal static readonly TimeSpan FirstRounds = TimeSpan.FromMinutes(1);

    private readonly Dictionary<(string Scheme, string? Pin), HttpClient> _http = [];
    private readonly Dictionary<string, CameraSession> _cameras = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CameraCredentials?> _credentials = new(StringComparer.Ordinal);
    private readonly List<Task> _running = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _inventoryChanged = new(0, 1);
    private CameraSettings _settings = CameraSettings.Empty;
    private CameraSessions _sessions = null!;
    private KnownCameras _known = null!;

    /// <inheritdoc />
    protected override string RootServerNativeId => ServerNativeId;

    internal IReadOnlyDictionary<string, CameraSession> Cameras => _cameras;

    internal TimeProvider Time => Context.Time;

    /// <inheritdoc />
    public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        var result = await base.InitializeAsync(context, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return result;
        }

        var parsed = CameraSettingsParser.Parse(context.Settings);
        if (!parsed.IsSuccess)
        {
            return Result.Failure(parsed.Error);
        }

        _settings = parsed.Value;
        foreach (var set in _settings.CredentialSets)
        {
            _credentials[set] = await CredentialsAsync(set, ct).ConfigureAwait(false);
        }

        _known = new KnownCameras(context.Store);
        var known = await _known.LoadAsync(ct).ConfigureAwait(false);
        _sessions = new CameraSessions(context, _settings, Logger, InventoryChanged);
        foreach (var camera in _settings.Cameras)
        {
            _cameras[camera.Id] = Session(_sessions, camera, known.GetValueOrDefault(camera.Id) ?? new CameraFacts());
        }

        return Result.Success();
    }

    private CameraSession Session(CameraSessions shared, CameraDefinition camera, CameraFacts facts) =>
        new(shared, camera, _credentials[camera.Credentials], camera.DeviceService is { } service ? Http(service, camera.PinSha256) : null, facts);

    /// <summary>One client for all cameras with the same trust. The time limit is the one of each request.</summary>
    private HttpClient Http(Uri service, string? pin)
    {
        if (!_http.TryGetValue((service.Scheme, pin), out var http))
        {
            _http[(service.Scheme, pin)] = http = Context.Http.CreateClient(new HttpClientOptions(new Uri(service.GetLeftPart(UriPartial.Authority)),
                Timeout.InfiniteTimeSpan, pin, pin is null ? _settings.CustomCaPem : null, _settings.AllowInsecureHttp) { FollowRedirects = false });
        }

        return http;
    }

    private async ValueTask<CameraCredentials?> CredentialsAsync(string set, CancellationToken ct)
    {
        using var user = await Context.Secrets.GetAsync(CameraSettings.UserSecret(set), ct).ConfigureAwait(false);
        using var password = await Context.Secrets.GetAsync(CameraSettings.PasswordSecret(set), ct).ConfigureAwait(false);
        var credentials = new CameraCredentials(user?.UseAsString(s => s) ?? string.Empty, password?.UseAsString(s => s) ?? string.Empty);

        // Without a user the camera is asked without one; it says itself when that is not enough.
        return credentials.Usable ? credentials : null;
    }

    // ------------------------------------------------------------------ inventory

    /// <inheritdoc />
    public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(Describe());

    private InventorySnapshot Describe() => new(
        [new InventoryServerItem(ServerNativeId, null, "cameras.server", TypeVersion, "IP cameras", new Dictionary<string, WpValue>())],
        [.. _cameras.Values.Select(Describe)], true);

    private static InventoryDeviceItem Describe(CameraSession session)
    {
        var (camera, facts) = (session.Camera, session.Facts);
        var attributes = new Dictionary<string, WpValue>(StringComparer.Ordinal) { ["address"] = WpValue.String(camera.Address) };
        foreach (var (name, value) in new[]
        {
            ("manufacturer", facts.Manufacturer), ("model", facts.Model), ("firmware", facts.Firmware), ("serial", facts.Serial), ("codec", facts.Codec),
        })
        {
            if (value is not null)
            {
                attributes[name] = WpValue.String(value);
            }
        }

        // What is not known to work is not offered.
        string[] unsupported = [.. facts.Ptz && camera.Ptz ? Array.Empty<string>() : ["ptz"], .. facts.Tamper && camera.Events ? Array.Empty<string>() : ["tamper"]];
        return new InventoryDeviceItem(camera.Id, ServerNativeId, null, CameraType, TypeVersion, camera.Name, attributes, unsupported, []);
    }

    private static byte[] Hash(InventorySnapshot snapshot)
    {
        var text = new StringBuilder();
        foreach (var device in snapshot.Devices)
        {
            text.Append(device.NativeId).Append('\u001f').Append(device.VendorName).Append('\u001f').AppendJoin(',', device.UnsupportedOptionalCapabilities);
            foreach (var (name, value) in device.VendorAttributes)
            {
                text.Append('\u001f').Append(name).Append('=').Append(value.ToString());
            }

            text.Append('\u001e');
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>Tells the runtime the inventory when it is another one than last time, and remembers it.</summary>
    private async ValueTask ReportInventoryAsync(CancellationToken ct)
    {
        var snapshot = Describe();
        var hash = Hash(snapshot);
        var before = await Context.Store.GetAsync(InventoryHashKey, ct).ConfigureAwait(false);
        if (before is not null && before.AsSpan().SequenceEqual(hash))
        {
            return;
        }

        if (before is not null)
        {
            Context.Sink.ReportInventoryChanged(snapshot);
        }

        await _known.SaveAsync(_cameras.Values.Select(c => (c.Camera.Id, c.Facts)), ct).ConfigureAwait(false);
        await Context.Store.SetAsync(InventoryHashKey, hash, ct).ConfigureAwait(false);
    }

    private void InventoryChanged()
    {
        try
        {
            _inventoryChanged.Release();
        }
        catch (SemaphoreFullException)
        {
            // A report is due already.
        }
    }

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        Context.Sink.ReportServerHealth(ServerNativeId, Connectivity.Online);
        await ReportInventoryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// When the rounds of a camera come, so that not all cameras are asked in the same moment, also after a restart of the node: the first rounds within a minute,
    /// or little would be known for long, and from the second one on over the whole interval.
    /// </summary>
    internal static (TimeSpan Begin, TimeSpan Second) Spread(int index, int count, TimeSpan interval)
    {
        var first = interval < FirstRounds ? interval : FirstRounds;
        return (first * index / count, first + ((interval - first) * index / count));
    }

    /// <summary>Starts the supervision of the cameras. None is waited for: one that hangs must not keep the others waiting.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A completed task.</returns>
    protected override ValueTask OnConnectedAsync(CancellationToken ct)
    {
        if (_running.Count == 0)
        {
            var sessions = _cameras.Values.ToList();
            var onvif = sessions.Count(s => s.Camera.DeviceService is not null);
            CamerasLog.Started(Logger, onvif, sessions.Count - onvif);

            for (var i = 0; i < sessions.Count; i++)
            {
                var (begin, second) = Spread(i, sessions.Count, _settings.HealthInterval);
                _running.Add(sessions[i].RunAsync(begin, second, ReportAlive, _stop.Token));
                if (sessions[i].Events is { } events)
                {
                    _running.Add(events.RunAsync(_stop.Token));
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    protected override async ValueTask RunConnectedAsync(CancellationToken ct)
    {
        while (true)
        {
            await _inventoryChanged.WaitAsync(ct).ConfigureAwait(false);
            await Task.Delay(InventoryDebounce, Context.Time, ct).ConfigureAwait(false);
            await ReportInventoryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll([.. _running, .. _cameras.Values.Select(c => c.Video.EndAsync(ct))]).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The requests are cancelled; their connections are closed below.
        }
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        foreach (var http in _http.Values)
        {
            http.Dispose();
        }

        _http.Clear();
        foreach (var camera in _cameras.Values)
        {
            camera.Dispose();
        }

        _sessions?.Dispose();
        _inventoryChanged.Dispose();
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public async ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.IncludeServers)
        {
            Context.Sink.ReportServerHealth(ServerNativeId, Connectivity.Online);
        }

        // Of all cameras, those that are offline are not asked again here: their next round is due anyway, and each takes the whole time limit.
        var cameras = scope.Devices is { } devices
            ? devices.Where(d => d.Key.ServerNativeId == ServerNativeId).Select(d => _cameras.GetValueOrDefault(d.Key.NativeId)).OfType<CameraSession>().Select(c => (c, true))
            : _cameras.Values.Select(c => (c, c.State?.Connectivity != Connectivity.Offline));
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        await Task.WhenAll(cameras.Select(async c =>
        {
            var (camera, ask) = c;
            if (ask)
            {
                await camera.RoundAsync(scope.Devices is null ? CommandPriority.Background : CommandPriority.Normal, lookAtStream: true, report: true, both.Token).ConfigureAwait(false);
            }

            camera.Report();
        })).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ connection test

    /// <inheritdoc />
    public override async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        // A first round of some cameras, with sessions of its own: nothing is reported or kept.
        using var shared = new CameraSessions(Context, _settings, Logger, () => { });
        var tested = _settings.Cameras.Take(TestLimit).Select(c => Session(shared, c, new CameraFacts())).ToList();
        try
        {
            await Task.WhenAll(tested.Select(s => s.RoundAsync(CommandPriority.Normal, lookAtStream: true, report: false, ct).AsTask())).ConfigureAwait(false);
            var steps = tested.ToDictionary(s => "camera." + s.Camera.Id, s => s.Problem is { } problem ? "warning: " + problem : "ok (" + (s.Facts.Codec ?? "?") + ")", StringComparer.Ordinal);
            var wrong = tested.Where(s => s.Problem is not null).ToList();
            var message = tested.Count == 0 ? ConnectorMessage.Of(CamerasMessages.TestEmpty)
                : ConnectorMessage.Of(CamerasMessages.TestSummary, ("tested", tested.Count), ("cameras", _settings.Cameras.Count));
            if (wrong.Count > 0)
            {
                // The first one, with what to do: the steps are not shown to a person. The next test tells the next one.
                var problem = wrong[0].Problem!;
                message = ConnectorMessage.Of(CamerasMessages.Problem(problem), ("camera", wrong[0].Camera.Name));
                if (wrong.Count == tested.Count)
                {
                    return ConnectionTestResult.Failed(Category(problem), message);
                }
            }

            return new ConnectionTestResult(true, null, message, new ServerIdentity("IP cameras", null, null, steps));
        }
        finally
        {
            tested.ForEach(s => s.Dispose());
        }
    }

    private static FailureCategory Category(string problem) => problem switch
    {
        CameraProblems.Unreachable => FailureCategory.Unreachable,
        CameraProblems.CertificateNotTrusted => FailureCategory.TlsError,
        CameraProblems.PasswordRefused or CameraProblems.PasswordInClear => FailureCategory.AuthenticationFailed,
        CameraProblems.ProfileMissing => FailureCategory.InvalidSettings,
        _ => FailureCategory.RefusedBySystem,
    };
}
