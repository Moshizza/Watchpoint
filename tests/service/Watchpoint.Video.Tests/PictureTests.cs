using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Pictures;
using Watchpoint.Video.Internal.Streams;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Tests;

/// <summary>Pictures and bookmarks (spec VID §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class PictureTests
{
    private static readonly DateTimeOffset _now = ScriptedVideoProvider.T0;
    private readonly FakeTimeProvider _time = new(_now);
    private readonly FakeGrants _grants = new();
    private readonly FakeCameras _cameras = new();
    private readonly FakeAudit _audit = new();
    private readonly FakePictureFiles _files = new();
    private readonly VideoRights _rights;
    private readonly PictureService _service;

    public PictureTests()
    {
        _rights = new VideoRights(_grants, _time);
        _files.Time = _time;
        var pictures = new PictureFiles(_files, new VideoSettings());
        _service = new PictureService(_rights, _cameras, new Channel(_cameras.Provider, pictures), pictures, new Frames(null!, null!, new FakeGo2rtc { HasDecoder = false }, _time), _files, _audit, new FakeNames(), _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_023_A_picture_is_stored_with_what_it_shows_and_for_how_long()
    {
        var live = (await TakeAsync()).Value;

        (live.Name, live.ContentType, live.CreatedBy, live.CreatedByModule).ShouldBe(("Gate 2026-12-25 10-00-00.jpg", "image/jpeg", VideoHarness.Alice.User, "video"));
        live.ExpiresAt.ShouldBe(_now.AddDays(90));
        PictureFiles.Of(live).ShouldBe((VideoHarness.Camera, _now, false));
        PictureFiles.Of((await TakeAsync(_now.AddHours(-1))).Value).ShouldBe((VideoHarness.Camera, _now.AddHours(-1), true));
        _audit.Records.Select(r => r.Action.Value).ShouldBe(["video.snapshotTaken", "video.snapshotTaken"]);
        _audit.Records.First().Details!.Value.GetProperty("file").GetString().ShouldBe(live.Id.Value.ToString("D"));

        // The picture of an alarm belongs to it, and has no time of its own.
        var alarm = AlarmId.New();
        var ofAlarm = (await _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, alarm, Ct)).Value;
        (ofAlarm.ExpiresAt, ofAlarm.CreatedBy).ShouldBe((null, null));
        _files.References[^1].ShouldBe(new FileRef(ofAlarm.Id, "alarms", "alarm", alarm.Value, "snapshot"));
        _audit.Records.Count.ShouldBe(2, "its timeline says so");
    }

    [Fact]
    public async Task VID_U_023_A_picture_needs_the_right_for_what_it_shows()
    {
        _grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));
        (await TakeAsync(_now.AddHours(-3))).Error.Code.Value.ShouldBe(VideoErrors.LookbackExceeded);
        (await TakeAsync(_now)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        _grants.Denied["video.live"] = "common.forbidden";
        (await TakeAsync()).Error.Code.Value.ShouldBe("common.forbidden");
        (await TakeAsync(_now.AddHours(-1))).IsSuccess.ShouldBeTrue();
        _grants.Denied["operate.devices.view"] = "common.forbidden";
        (await TakeAsync(_now.AddHours(-1))).Error.Code.Value.ShouldBe("registry.device.not_found");
    }

    [Fact]
    public async Task VID_U_095_Who_opens_a_stored_picture_needs_the_right_now()
    {
        var policy = new PicturePolicy(_rights);
        var live = (await TakeAsync()).Value;
        var recorded = (await TakeAsync(_now.AddHours(-1))).Value;
        var ofAlarm = (await _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, AlarmId.New(), Ct)).Value;
        async Task<(bool, bool, bool)> OpensAsync() => (await policy.CanReadAsync(live, [], new Person(VideoHarness.Alice.User), Ct), await policy.CanReadAsync(recorded, [], new Person(VideoHarness.Alice.User), Ct),
            await policy.CanReadAsync(ofAlarm, _files.References, new Person(VideoHarness.Alice.User), Ct));

        (await OpensAsync()).ShouldBe((true, true, true));
        _grants.Denied["video.live"] = "common.forbidden";
        (await OpensAsync()).ShouldBe((false, true, false), "that the alarm is visible does not open its picture");
        _grants.Denied.Clear();
        _grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));
        _time.Advance(TimeSpan.FromHours(2));
        (await OpensAsync()).ShouldBe((true, false, true));
        (await policy.CanReadAsync(live with { Metadata = new Dictionary<string, string>() }, [], new Person(VideoHarness.Alice.User), Ct)).ShouldBeFalse();
        (await policy.CanUploadAsync(null, new Person(VideoHarness.Alice.User), Ct)).ShouldBeFalse();
        (await policy.CanDeleteAsync(live, [], new Person(VideoHarness.Alice.User), Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task VID_U_096_A_person_takes_so_many_pictures_of_a_camera_in_a_minute()
    {
        for (var i = 0; i < PictureService.Limit; i++)
        {
            (await TakeAsync()).IsSuccess.ShouldBeTrue();
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoErrors.SnapshotLimitReached);
        (await _service.TakeAsync(TestIds.Device(2), null, VideoHarness.Alice, null, Ct)).IsSuccess.ShouldBeTrue("another camera");
        (await _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice with { User = TestIds.User(2) }, null, Ct)).IsSuccess.ShouldBeTrue("another person");
        (await _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, AlarmId.New(), Ct)).IsSuccess.ShouldBeTrue("an alarm is not held up");

        _time.Advance(TimeSpan.FromSeconds(50));
        (await TakeAsync()).IsSuccess.ShouldBeTrue();
        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoErrors.SnapshotLimitReached, "one is a minute old, not all");
    }

    [Fact]
    public async Task VID_U_141_The_pictures_of_an_automation_are_counted_and_name_their_run_also_those_of_an_alarm()
    {
        var run = AutomationRunId.New();
        var robot = VideoHarness.Alice with { Run = run };
        for (var i = 0; i < PictureService.Limit; i++)
        {
            (await _service.TakeAsync(VideoHarness.Camera, null, robot, i % 2 == 0 ? null : AlarmId.New(), Ct)).IsSuccess.ShouldBeTrue();
        }

        (await _service.TakeAsync(VideoHarness.Camera, null, robot, AlarmId.New(), Ct)).Error.Code.Value.ShouldBe(VideoErrors.SnapshotLimitReached);
        _audit.Records.Count.ShouldBe(PictureService.Limit);
        _audit.Records.ShouldAllBe(r => r.Details!.Value.GetProperty("run").GetString() == run.Value.ToString("D"));
    }

    [Fact]
    public async Task VID_U_097_Why_there_is_no_picture_is_told_and_nothing_is_stored()
    {
        _cameras.Provider.Refusal = VideoProviderErrors.UnsupportedError("snapshot");
        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        _cameras.Provider.Refusal = null;
        _files.Refusal = Error.Unavailable("files.storage.full");
        (await TakeAsync()).Error.Code.Value.ShouldBe("files.storage.full");
        _files.All.ShouldBeEmpty();
        _audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_110_A_picture_that_was_stored_is_in_the_audit_trail_also_when_the_person_left_meanwhile()
    {
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _cameras.Provider.Before = _ => gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, null, gone.Token));

        var file = _files.All.Values.ShouldHaveSingleItem();
        _audit.Records.ShouldHaveSingleItem().Details!.Value.GetProperty("file").GetString().ShouldBe(file.Id.Value.ToString("D"));
    }

    [Theory]
    [InlineData("a/b:c\"<d>|?*", "abcd")]
    [InlineData("..", "camera")]
    [InlineData("بوابة 1", "بوابة 1")]
    public async Task VID_U_023_The_name_of_the_file_is_the_camera_and_the_time(string camera, string name)
    {
        _cameras.Name = camera;

        (await TakeAsync()).Value.Name.ShouldBe(name + " 2026-12-25 10-00-00.jpg");
    }

    [Fact]
    public async Task VID_U_026_A_bookmark_needs_the_look_back_and_a_text()
    {
        _grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));
        async Task<string?> MarkAsync(DateTimeOffset at, string text = " Door forced ", TimeSpan? duration = null) =>
            await _service.MarkAsync(VideoHarness.Camera, at, duration, text, VideoHarness.Alice, null, Ct) is { IsSuccess: false } no ? no.Error.Code.Value : null;

        (await MarkAsync(_now.AddHours(-1), duration: TimeSpan.FromSeconds(9))).ShouldBeNull();
        _cameras.Provider.Calls[^1].ShouldBe($"bookmark {_now.AddHours(-1):O} 00:00:09 Door forced");
        _audit.Records.Single().Action.Value.ShouldBe("video.bookmarkCreated");
        (await MarkAsync(_now.AddHours(-3))).ShouldBe(VideoErrors.LookbackExceeded);
        (await MarkAsync(_now.AddSeconds(1))).ShouldBe("common.validation.failed");
        (await MarkAsync(_now, " ")).ShouldBe("common.validation.failed");
        (await MarkAsync(_now, new string('x', 501))).ShouldBe("common.validation.failed");
        (await MarkAsync(_now, duration: TimeSpan.FromHours(3))).ShouldBe("common.validation.failed");
        _cameras.Provider.Refusal = VideoProviderErrors.UnsupportedError("bookmarks");
        (await MarkAsync(_now)).ShouldBe(VideoProviderErrors.Unsupported);
        _audit.Records.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_111_The_bookmark_of_an_alarm_whose_clock_is_ahead_is_set_now()
    {
        (await _service.MarkAsync(VideoHarness.Camera, _now.AddSeconds(3), null, "Door forced", VideoHarness.Alice, AlarmId.New(), Ct)).IsSuccess.ShouldBeTrue();
        _cameras.Provider.Calls[^1].ShouldStartWith($"bookmark {_now:O} ");
        (await _service.MarkAsync(VideoHarness.Camera, _now.AddSeconds(-3), null, "Door forced", VideoHarness.Alice, AlarmId.New(), Ct)).IsSuccess.ShouldBeTrue();
        _cameras.Provider.Calls[^1].ShouldStartWith($"bookmark {_now.AddSeconds(-3):O} ");
        (await _service.MarkAsync(VideoHarness.Camera, _now.AddSeconds(3), null, "Door forced", VideoHarness.Alice, null, Ct)).Error.Code.Value.ShouldBe("common.validation.failed", "a person chose the time");
    }

    [Fact]
    public async Task VID_U_126_The_bookmark_of_an_alarm_waits_a_moment_for_the_recorder()
    {
        Task<Result> MarkAsync(DateTimeOffset at, AlarmId? alarm) => _service.MarkAsync(VideoHarness.Camera, at, null, "Door forced", VideoHarness.Alice, alarm, Ct);
        async Task AskedAsync(int calls)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            await Eventually.UntilAsync(() => _cameras.Provider.Calls.Count == calls, TestTimeouts.Default, $"asked {calls} times", ct: Ct);
        }

        // Written after two seconds: the bookmark is at the time of the alarm.
        _cameras.Provider.Refusal = VideoProviderErrors.NoRecordingError();
        var marking = MarkAsync(_now, AlarmId.New());
        (marking.IsCompleted, _cameras.Provider.Calls.Count).ShouldBe((false, 1));
        _cameras.Provider.Refusal = null;
        await AskedAsync(2);
        (await marking).IsSuccess.ShouldBeTrue();
        _cameras.Provider.Calls[^1].ShouldStartWith($"bookmark {_now:O} ");

        // Never written: refused when the alarm is ten seconds old.
        _cameras.Provider.Refusal = VideoProviderErrors.NoRecordingError();
        marking = MarkAsync(_now.AddSeconds(2), AlarmId.New());
        for (var calls = 4; calls <= 8; calls++)
        {
            marking.IsCompleted.ShouldBeFalse();
            await AskedAsync(calls);
        }

        (await marking).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);

        // Asked once: an older alarm, a person, another refusal.
        (await MarkAsync(_now, AlarmId.New())).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        (await MarkAsync(_time.GetUtcNow(), null)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        _cameras.Provider.Refusal = VideoProviderErrors.UnsupportedError("bookmarks");
        (await MarkAsync(_time.GetUtcNow(), AlarmId.New())).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        _cameras.Provider.Calls.Count.ShouldBe(11);
    }

    private Task<Result<FileInfo>> TakeAsync(DateTimeOffset? at = null) => _service.TakeAsync(VideoHarness.Camera, at, VideoHarness.Alice, null, Ct);

    /// <summary>The node that runs the connection, here the same one.</summary>
    internal sealed class Channel(IVideoProvider provider, PictureFiles pictures) : IConnectionVideoChannel
    {
        public Task<Result<VideoMessage>> CallAsync(ConnectionId connection, VideoMessage request, CancellationToken ct) => throw new NotSupportedException();

        public async Task<Result<FileId>> StoreAsync(ConnectionId connection, VideoMessage request, System.Text.Json.JsonElement note, CancellationToken ct)
        {
            connection.ShouldBe(FakePtz.Connection);
            return await pictures.StoreAsync(await VideoCalls.ServeAsync(provider, new EveryDevice(), request, ct), note, ct);
        }
    }

    private sealed class EveryDevice : Watchpoint.Integration.Abstractions.Context.IDeviceMap
    {
        public IReadOnlyCollection<Watchpoint.Integration.Abstractions.Model.DeviceHandle> All => [];

        public event EventHandler<Watchpoint.Integration.Abstractions.Context.DeviceMapChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public bool TryGet(Watchpoint.Integration.Abstractions.Model.DeviceKey key, out Watchpoint.Integration.Abstractions.Model.DeviceHandle handle)
        {
            handle = new(key, "video.camera", "1.0.0", new Dictionary<string, Watchpoint.Kernel.Values.WpValue>(), []);
            return true;
        }
    }
}

/// <summary>Somebody who opens a file.</summary>
internal sealed class Person(UserId user) : ICurrentUser
{
    public bool IsAuthenticated => true;

    public UserId UserId => user;

    public SessionId SessionId => VideoHarness.Alice.Session;

    public ClientKind ClientKind => ClientKind.Desktop;

    public bool IsAdministrator => false;

    public string Language => "en";

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<Watchpoint.Api.Contracts.IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The files of the site, in memory.</summary>
internal sealed class FakePictureFiles : IFileStore
{
    public TimeProvider Time { get; set; } = TimeProvider.System;

    public Dictionary<FileId, FileInfo> All { get; } = [];

    public List<FileRef> References { get; } = [];

    public Error? Refusal { get; set; }

    /// <summary>Gets or sets what happens while a file is stored.</summary>
    public Action? Stored { get; set; }

    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
    {
        if (Refusal is { } no)
        {
            return no;
        }

        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        var id = FileId.New();
        if (file.InitialReference is { } reference)
        {
            References.Add(reference with { File = id });
        }

        Stored?.Invoke();
        var category = new FileCategory(file.Category, "video", 1, new HashSet<string>());
        return All[id] = new FileInfo(id, file.Name, file.ContentType!, copy.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(copy.ToArray())), category, file.CreatedBy, file.CreatedByModule, Time.GetUtcNow(),
            file.Retention is { } kept ? Time.GetUtcNow() + kept : null, file.Metadata ?? new Dictionary<string, string>(), FileState.Available);
    }

    public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<Result<FileInfo>>(All[id]);
    }

    public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct)
    {
        All.Remove(id);
        return Task.FromResult(Result.Success());
    }

    public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) => throw new NotSupportedException();
}
