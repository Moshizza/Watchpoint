using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Files.Internal.Http;
using Watchpoint.Files.Internal.Signing;
using Watchpoint.Files.Internal.Uploads;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Tests;

[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileHttpTests : IDisposable
{
    private readonly FilesHarness _h = new(quota: 10_000, max: 5_000);
    private readonly FakeVault _vault = new();
    private readonly FakeUser _user = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private UploadSessionService Uploads => new(_h.Factory, _h.Blobs(), _h.Store, _h.Categories, _h.Settings(_h.Node), _h.Clock);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_009_Chunks_in_any_order_and_repeated_assemble_to_the_announced_file()
    {
        var bytes = Png(3000);
        var uploads = Uploads;
        var session = (await uploads.CreateAsync(new NewUpload("plan.png", Plan, 3000, Hash(bytes)), _user.UserId, Ct)).Value;

        async Task<UploadSession> Send(int from, int to) =>
            (await uploads.WriteAsync(session.UploadId, _user.UserId, from, to, 3000, new BodyStream(bytes[from..(to + 1)]), Ct)).Value;

        (await Send(2000, 2999)).Received.ShouldBe([[2000L, 2999L]]);
        await Send(0, 999);
        (await Send(0, 999)).Received.ShouldBe([[0L, 999L], [2000L, 2999L]]);
        (await uploads.CompleteAsync(session.UploadId, _user.UserId, Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadIncomplete);
        (await Send(500, 1999)).Received.ShouldBe([[0L, 2999L]]);

        var file = (await uploads.CompleteAsync(session.UploadId, _user.UserId, Ct)).Value;

        (file.Sha256, file.Size).ShouldBe((Hash(bytes), 3000L));
        // The session stays for its lifetime, to tell a client that lost the answer; it reserves nothing any more.
        (await uploads.GetAsync(session.UploadId, _user.UserId, Ct)).Value.FileId.ShouldBe(file.Id.Value);
        (await uploads.CompleteAsync(session.UploadId, _user.UserId, Ct)).Value.Id.ShouldBe(file.Id);
        (await uploads.WriteAsync(session.UploadId, _user.UserId, 0, 9, 3000, new MemoryStream(new byte[10]), Ct)).Error.Code.Value
            .ShouldBe(FileErrors.UploadRangeInvalid);
        (await uploads.CreateAsync(new NewUpload("b.png", Plan, 5000), _user.UserId, Ct)).IsSuccess.ShouldBeTrue();
        File.Exists(_h.Blobs().UploadPath(session.UploadId)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_009_A_chunk_that_does_not_fit_counts_for_nothing_and_only_the_owner_sees_the_session()
    {
        var uploads = Uploads;
        var session = (await uploads.CreateAsync(new NewUpload("a.png", Plan, 100), _user.UserId, Ct)).Value;
        async Task<string> Refused(long first, long last, long total, int sent) =>
            (await uploads.WriteAsync(session.UploadId, _user.UserId, first, last, total, new MemoryStream(new byte[sent]), Ct)).Error.Code.Value;

        (await Refused(0, 100, 100, 101)).ShouldBe(FileErrors.UploadRangeInvalid);
        (await Refused(0, 9, 101, 10)).ShouldBe(FileErrors.UploadRangeInvalid);
        (await Refused(0, 9, 100, 9)).ShouldBe(FileErrors.UploadRangeInvalid);
        (await Refused(0, 9, 100, 11)).ShouldBe(FileErrors.UploadRangeInvalid);
        (await uploads.GetAsync(session.UploadId, _user.UserId, Ct)).Value.Received.ShouldBeEmpty();
        (await uploads.GetAsync(session.UploadId, UserId.New(), Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadNotFound);
    }

    [Fact]
    public async Task FIL_U_009_A_wrong_hash_ends_the_session_and_an_expired_one_is_collected()
    {
        var uploads = Uploads;
        var bytes = Png(100);
        var wrong = (await uploads.CreateAsync(new NewUpload("a.png", Plan, 100, Hash(Png(100, 9))), _user.UserId, Ct)).Value;
        await uploads.WriteAsync(wrong.UploadId, _user.UserId, 0, 99, 100, new MemoryStream(bytes), Ct);

        (await uploads.CompleteAsync(wrong.UploadId, _user.UserId, Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadHashMismatch);
        (await uploads.GetAsync(wrong.UploadId, _user.UserId, Ct)).IsSuccess.ShouldBeFalse();

        var old = (await uploads.CreateAsync(new NewUpload("a.png", Plan, 100), _user.UserId, Ct)).Value;
        await uploads.WriteAsync(old.UploadId, _user.UserId, 0, 9, 100, new MemoryStream(bytes[..10]), Ct);
        _h.Clock.Advance(TimeSpan.FromHours(25));
        (await uploads.GetAsync(old.UploadId, _user.UserId, Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadNotFound);
        await _h.Collector.RunAsync(Ct);
        await using var db = _h.Factory.CreateDbContext();
        db.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_016_An_open_upload_reserves_its_size()
    {
        var uploads = Uploads;
        (await uploads.CreateAsync(new NewUpload("a.png", Plan, 5000), _user.UserId, Ct)).IsSuccess.ShouldBeTrue();
        (await uploads.CreateAsync(new NewUpload("b.png", Plan, 5000), _user.UserId, Ct)).IsSuccess.ShouldBeTrue();

        (await uploads.CreateAsync(new NewUpload("c.png", Plan, 1), _user.UserId, Ct)).Error.Code.Value.ShouldBe(FileErrors.QuotaExceeded);
        (await _h.Store.PutAsync(NewPng(), new MemoryStream(Png()), Ct)).Error.Code.Value.ShouldBe(FileErrors.QuotaExceeded);
    }

    [Fact]
    public async Task FIL_U_010_A_download_is_an_attachment_that_no_browser_runs()
    {
        var file = await _h.PutAsync("a,b\r\n"u8.ToArray(), NewPng("Étage \"1\".csv") with { ContentType = "text/csv" });

        var (response, body) = await DownloadAsync(file, inline: true);

        response.StatusCode.ShouldBe(200);
        response.Headers.ContentDisposition.ToString().ShouldStartWith("attachment");
        response.Headers.ContentDisposition.ToString().ShouldContain("filename*=UTF-8''%C3%89tage");
        response.ContentType.ShouldBe("text/csv; charset=utf-8");
        response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        response.Headers.ContentSecurityPolicy.ToString().ShouldBe("default-src 'none'; sandbox");
        response.Headers.ETag.ToString().ShouldBe($"\"{file.Sha256}\"");
        response.ContentLength.ShouldBe(5);
        body.ShouldBe("a,b\r\n"u8.ToArray());
    }

    [Fact]
    public async Task FIL_U_010_Only_an_image_is_shown_inline_and_svg_is_sandboxed()
    {
        var png = await _h.PutAsync(Png());
        var svg = await _h.PutAsync("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), NewPng("a.svg") with { ContentType = "image/svg+xml" });

        (await DownloadAsync(png, inline: true)).Response.Headers.ContentDisposition.ToString().ShouldStartWith("inline");
        (await DownloadAsync(png)).Response.Headers.ContentDisposition.ToString().ShouldStartWith("attachment");
        var shown = (await DownloadAsync(svg, inline: true)).Response;
        shown.Headers.ContentDisposition.ToString().ShouldStartWith("attachment");
        shown.Headers.ContentSecurityPolicy.ToString().ShouldBe("default-src 'none'; style-src 'unsafe-inline'; sandbox");
    }

    [Theory]
    [InlineData("bytes=10-14", 206, "bytes 10-14/40", 10, 5)]
    [InlineData("bytes=35-", 206, "bytes 35-39/40", 35, 5)]
    [InlineData("bytes=-4", 206, "bytes 36-39/40", 36, 4)]
    [InlineData("bytes=38-99", 206, "bytes 38-39/40", 38, 2)]
    [InlineData("bytes=40-", 416, "bytes */40", 0, 0)]
    [InlineData("bytes=0-1,4-5", 200, "", 0, 40)]
    [InlineData("items=0-1", 200, "", 0, 40)]
    public async Task FIL_U_010_Ranges_are_served(string range, int status, string contentRange, int from, int length)
    {
        var bytes = Png();
        var file = await _h.PutAsync(bytes);

        var (response, body) = await DownloadAsync(file, request => request.Headers.Range = range);

        response.StatusCode.ShouldBe(status);
        response.Headers.ContentRange.ToString().ShouldBe(contentRange);
        body.ShouldBe(bytes.AsSpan(from, length).ToArray());
    }

    [Fact]
    public async Task FIL_U_010_A_known_etag_gets_304_and_a_stale_if_range_gets_everything()
    {
        var file = await _h.PutAsync(Png());

        var (same, body) = await DownloadAsync(file, r => r.Headers.IfNoneMatch = $"\"{file.Sha256}\"");
        var (stale, whole) = await DownloadAsync(file, r => { r.Headers.Range = "bytes=0-1"; r.Headers.IfRange = "\"old\""; });

        (same.StatusCode, body.Length).ShouldBe((304, 0));
        (stale.StatusCode, whole.Length).ShouldBe((200, 40));
    }

    [Fact]
    public async Task FIL_U_011_A_signed_address_works_for_that_file_and_user_until_it_expires()
    {
        var file = await _h.PutAsync(Png(40, 1));
        var other = await _h.PutAsync(Png(40, 2));
        var (urls, access) = Signing(allow: true);
        _ = access;

        var query = Query((await urls.CreateSignedUrlAsync(file.Id, _user, TimeSpan.FromHours(1), "inline", Ct)).Value);

        query.Expires.ShouldBe(_h.Clock.GetUtcNow().Add(UrlSigner.MaxLifetime).ToUnixTimeSeconds());
        (await urls.VerifyAsync(file.Id.Value, query, Ct)).ShouldBeNull();
        foreach (var (target, altered) in (IEnumerable<(Guid, SignedQuery)>)[(other.Id.Value, query), (file.Id.Value, query with { Expires = query.Expires + 1 }),
            (file.Id.Value, query with { User = Guid.CreateVersion7() }), (file.Id.Value, query with { Disposition = "attachment" }),
            (file.Id.Value, query with { KeyId = "209901" }), (file.Id.Value, query with { Signature = "x" })])
        {
            (await urls.VerifyAsync(target, altered, Ct))!.Code.Value.ShouldBe(FileErrors.InvalidSignature);
        }

        _h.Clock.Advance(UrlSigner.MaxLifetime);
        (await urls.VerifyAsync(file.Id.Value, query, Ct))!.Code.Value.ShouldBe(FileErrors.UrlExpired);
    }

    [Fact]
    public async Task FIL_U_011_A_new_months_key_still_accepts_what_the_last_one_signed()
    {
        var file = await _h.PutAsync(Png());
        _h.Clock.AdvanceTo(new DateTimeOffset(2026, 3, 31, 23, 59, 0, TimeSpan.Zero));
        var (urls, _) = Signing(allow: true);
        var old = Query((await urls.CreateSignedUrlAsync(file.Id, _user, TimeSpan.FromMinutes(10), null, Ct)).Value);

        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        var fresh = Query((await urls.CreateSignedUrlAsync(file.Id, _user, TimeSpan.FromMinutes(10), null, Ct)).Value);

        fresh.KeyId.ShouldNotBe(old.KeyId);
        (await urls.VerifyAsync(file.Id.Value, old, Ct)).ShouldBeNull();
        (await urls.VerifyAsync(file.Id.Value, fresh, Ct)).ShouldBeNull();
        _vault.Count.ShouldBe(2);

        // Another node reads the same keys from the vault.
        (await Signing(allow: true).Urls.VerifyAsync(file.Id.Value, old, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task FIL_U_011_A_sensitive_file_is_signed_for_a_minute_and_nothing_is_signed_without_the_right()
    {
        _h.Categories.Register(new FileCategory("test.secret", "test", 1000, new HashSet<string> { "image/png" }, Sensitive: true));
        var file = await _h.PutAsync(Png(), NewPng(category: "test.secret"));

        var query = Query((await Signing(allow: true, "test.secret").Urls.CreateSignedUrlAsync(file.Id, _user, TimeSpan.FromMinutes(15), null, Ct)).Value);
        var refused = await Signing(allow: false, "test.secret").Urls.CreateSignedUrlAsync(file.Id, _user, TimeSpan.FromMinutes(1), null, Ct);

        query.Expires.ShouldBe(_h.Clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds());
        refused.Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
    }

    [Fact]
    public async Task FIL_U_012_The_categorys_policy_decides_from_the_file_and_its_references()
    {
        var file = await _h.PutAsync(Png());
        var reference = new FileRef(file.Id, "syn", "plan", Guid.CreateVersion7());
        await _h.Store.AddAsync(reference, Ct);
        var policy = new FakePolicy(Plan) { Allow = true };
        var access = new FileAccessControl([policy], _h.Store, _h.Store);

        (await access.ReadableAsync(file.Id, _user, Ct)).IsSuccess.ShouldBeTrue();
        policy.Seen.ShouldBe([reference]);
        policy.Allow = false;
        (await access.ReadableAsync(file.Id, _user, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await access.CanUploadAsync(Plan, null, _user, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_012_Without_a_policy_nobody_gets_in()
    {
        var file = await _h.PutAsync(Png());
        var access = new FileAccessControl([], _h.Store, _h.Store);

        (await access.ReadableAsync(file.Id, _user, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await access.CanUploadAsync(Plan, null, _user, Ct)).ShouldBeFalse();
        (await access.CanDeleteAsync(file, _user, Ct)).ShouldBeFalse();
    }

    private (FileUrlService Urls, FileAccessControl Access) Signing(bool allow, string category = Plan)
    {
        var access = new FileAccessControl([new FakePolicy(category) { Allow = allow }], _h.Store, _h.Store);
        return (new FileUrlService(access, new UrlSigner(_vault, _h.Clock), _h.Clock), access);
    }

    private static SignedQuery Query(string url)
    {
        var values = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        return new SignedQuery(long.Parse(values["exp"], System.Globalization.CultureInfo.InvariantCulture), Guid.Parse(values["u"]),
            values["disposition"], values["kid"], values["sig"]);
    }

    private async Task<(HttpResponse Response, byte[] Body)> DownloadAsync(FileInfo file, Action<HttpRequest>? prepare = null, bool inline = false)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        var body = new MemoryStream();
        context.Response.Body = body;
        context.Request.Method = "GET";
        prepare?.Invoke(context.Request);
        await new DownloadResult(file, _h.Store, inline).ExecuteAsync(context);
        return (context.Response, body.ToArray());
    }

    private Task<(HttpResponse Response, byte[] Body)> DownloadAsync(FileInfo file, bool inline) => DownloadAsync(file, null, inline);

    private sealed class FakePolicy(string category) : IFileAccessPolicy
    {
        public bool Allow { get; set; }

        public IReadOnlyList<FileRef>? Seen { get; private set; }

        public string Category => category;

        public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(Allow);

        public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct)
        {
            Seen = references;
            return ValueTask.FromResult(Allow);
        }

        public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(Allow);
    }

    internal sealed class FakeUser : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(false);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }

    internal sealed class FakeVault : ISecretVault
    {
        private readonly List<(SecretMetadata Metadata, byte[] Value)> _secrets = [];

        public int Count => _secrets.Count;

        public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt,
            CancellationToken ct)
        {
            var id = SecretId.New();
            _secrets.Add((new SecretMetadata(id, name, kind, owner, default, default, null, null, 1), value.ToArray()));
            return Task.FromResult<Result<SecretId>>(id);
        }

        public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
            Task.FromResult<Result<SecretValue>>(SecretValue.Copy(_secrets.Single(s => s.Metadata.Id == id).Value));

        public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SecretMetadata>>([.. _secrets.Select(s => s.Metadata)]);

        public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
