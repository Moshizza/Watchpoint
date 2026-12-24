using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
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

/// <summary>The endpoints behind the real API pipeline, on a test server.</summary>
[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileApiTests : IAsyncLifetime
{
    private const string Secret = "test.secret";
    private readonly FilesHarness _h = new(max: 100_000);
    private readonly Policy _policy = new(Plan);
    private readonly Policy _secretPolicy = new(Secret);
    private readonly Tokens _tokens = new();
    private readonly Names _names = new();
    private WebApplication _app = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h.Categories.Register(new FileCategory(Secret, "test", 1000, new HashSet<string> { "image/png" }, Sensitive: true));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(_h.Clock);
        services.AddSingleton<ITokenService>(_tokens);
        services.AddSingleton<ISessionRegistry>(new NoSessions());
        services.AddSingleton<IAuditSink>(_h.Audit);
        services.AddSingleton<IUserNames>(_names);
        services.AddSingleton<IFileCategories>(_h.Categories);
        services.AddSingleton<IFileStore>(_h.Store);
        services.AddSingleton<IFileReferences>(_h.Store);
        services.AddSingleton(_h.Store);
        services.AddSingleton<IFileAccessPolicy>(_policy);
        services.AddSingleton<IFileAccessPolicy>(_secretPolicy);
        services.AddSingleton<ISecretVault, FileHttpTests.FakeVault>();
        services.AddSingleton<FilesMetrics>();
        services.AddSingleton<DownloadAudit>();
        services.AddSingleton<FileAccessControl>();
        services.AddSingleton<UrlSigner>();
        services.AddSingleton<FileUrlService>();
        services.AddSingleton(new UploadSessionService(_h.Factory, _h.Blobs(), _h.Store, _h.Categories, _h.Settings(_h.Node), _h.Clock));
        services.AddWatchpointApi(builder.Configuration, new SystemInfo(Guid.CreateVersion7(), "node-1", "development", "1.0.0", [], []), isProduction: false);
        _app = builder.Build();
        _app.UseWatchpointApi();
        _app.MapWatchpointApi();
        _app.MapFilesEndpoints();
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _h.Dispose();
    }

    [Fact]
    public async Task FIL_U_010_An_upload_is_stored_and_downloaded_again()
    {
        using var client = Client();
        var bytes = Png(500);

        var created = await client.PostAsync($"/api/v1/files?category={Plan}&ownerModule=syn&entityType=plan&entityId={Guid.CreateVersion7()}", Form(bytes), Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var file = await JsonAsync(created);
        var id = file.GetProperty("id").GetGuid();
        (await _h.Store.GetAsync(FileId.From(id), Ct)).ShouldHaveSingleItem().OwnerModule.ShouldBe("syn");
        (await client.GetByteArrayAsync($"/api/v1/files/{id}/content", Ct)).ShouldBe(bytes);
        (await JsonAsync(await client.GetAsync($"/api/v1/files/{id}", Ct))).GetProperty("sha256").GetString().ShouldBe(Hash(bytes));
    }

    [Fact]
    public async Task FIL_U_012_Without_the_right_nothing_is_read_stored_or_deleted()
    {
        var file = await _h.PutAsync(Png());
        using var client = Client();
        using var anonymous = _app.GetTestServer().CreateClient();
        _policy.Allow = false;

        (await client.GetAsync($"/api/v1/files/{file.Id.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/v1/files/{file.Id.Value}/content", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/v1/files/{file.Id.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/v1/files?category={Plan}", Form(Png()), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/v1/files/uploads", new { name = "a.png", category = Plan, size = 10 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await anonymous.GetAsync($"/api/v1/files/{file.Id.Value}/content", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/files?category={Plan}", Form(Png()), Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await _h.Store.GetInfoAsync(file.Id, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_012_Delete_needs_the_right_and_no_reference()
    {
        var file = await _h.PutAsync(Png());
        var reference = new FileRef(file.Id, "syn", "plan", Guid.CreateVersion7());
        await _h.Store.AddAsync(reference, Ct);
        using var client = Client();

        (await client.DeleteAsync($"/api/v1/files/{file.Id.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await _h.Store.RemoveAsync(reference, Ct);
        (await client.DeleteAsync($"/api/v1/files/{file.Id.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task FIL_U_003_A_body_over_the_category_limit_is_refused_with_413()
    {
        using var client = Client();

        var response = await client.PostAsync($"/api/v1/files?category={Secret}", Form(Png(80_000)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        _h.TempFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_009_A_resumable_upload_over_the_api()
    {
        using var client = Client();
        var bytes = Png(3000);
        var session = await JsonAsync(await client.PostAsJsonAsync("/api/v1/files/uploads", new { name = "a.png", category = Plan, size = 3000, sha256 = Hash(bytes) }, Ct));
        var url = $"/api/v1/files/uploads/{session.GetProperty("uploadId").GetGuid()}";

        async Task<HttpStatusCode> PutAsync(int from, int to)
        {
            var content = new ByteArrayContent(bytes, from, to - from + 1);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
            return (await client.PutAsync(url, content, Ct)).StatusCode;
        }

        (await PutAsync(1000, 2999)).ShouldBe(HttpStatusCode.OK);
        (await JsonAsync(await client.GetAsync(url, Ct))).GetProperty("received")[0][0].GetInt64().ShouldBe(1000);
        (await PutAsync(0, 999)).ShouldBe(HttpStatusCode.OK);
        var completed = await client.PostAsync(url + "/complete", null, Ct);

        completed.StatusCode.ShouldBe(HttpStatusCode.Created, await completed.Content.ReadAsStringAsync(Ct));
        (await JsonAsync(completed)).GetProperty("sha256").GetString().ShouldBe(Hash(bytes));
    }

    [Fact]
    public async Task FIL_U_011_A_signed_address_serves_one_file_without_sign_in_and_a_sensitive_download_is_audited()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        var other = await _h.PutAsync(Png(41), NewPng(category: Secret));
        var user = new FileHttpTests.FakeUser();
        var url = (await _app.Services.GetRequiredService<FileUrlService>().CreateSignedUrlAsync(file.Id, user, TimeSpan.FromMinutes(1), "inline", Ct)).Value;
        using var anonymous = _app.GetTestServer().CreateClient();

        var response = await anonymous.GetAsync(url, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        var record = _h.Audit.Records.ShouldHaveSingleItem();
        (record.Action.Value, record.Actor.Id).ShouldBe(("files.downloaded", user.UserId.Value));
        (await anonymous.GetAsync(url.Replace(file.Id.Value.ToString("D"), other.Id.Value.ToString("D"), StringComparison.Ordinal), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _h.Clock.Advance(TimeSpan.FromSeconds(61));
        (await anonymous.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task FIL_U_010_A_sensitive_file_is_audited_once_per_user_and_five_minutes_whatever_the_range()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        using var client = Client();
        using var other = Client();
        async Task GetAsync(HttpClient c, long from)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{file.Id.Value}/content") { Headers = { Range = new RangeHeaderValue(from, from) } };
            (await c.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        }

        // Starting at byte 1 is a download like any other.
        await GetAsync(client, 1);
        await GetAsync(client, 0);
        await GetAsync(client, 7);
        _h.Audit.Records.Count.ShouldBe(1);

        await GetAsync(other, 1);
        _h.Audit.Records.Count.ShouldBe(2);
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await GetAsync(client, 3);
        _h.Audit.Records.Count.ShouldBe(3);
    }

    [Fact]
    public async Task FIL_U_009_A_completion_asked_again_gets_the_same_file_and_a_running_one_says_so()
    {
        using var client = Client();
        var bytes = Png(100);
        var session = await JsonAsync(await client.PostAsJsonAsync("/api/v1/files/uploads", new { name = "a.png", category = Plan, size = 100 }, Ct));
        var id = session.GetProperty("uploadId").GetGuid();
        var url = $"/api/v1/files/uploads/{id}";
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 100);
        (await client.PutAsync(url, content, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await using (var db = _h.Factory.CreateDbContext())
        {
            await db.Uploads.ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, true), Ct);
        }

        var running = await client.PostAsync(url + "/complete", null, Ct);
        running.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await JsonAsync(running)).GetProperty("code").GetString().ShouldBe(FileErrors.UploadCompleting);
        await using (var db = _h.Factory.CreateDbContext())
        {
            await db.Uploads.ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, false), Ct);
        }

        var first = await JsonAsync(await client.PostAsync(url + "/complete", null, Ct));
        var again = await client.PostAsync(url + "/complete", null, Ct);

        again.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await JsonAsync(again)).GetProperty("id").GetGuid().ShouldBe(first.GetProperty("id").GetGuid());
        (await JsonAsync(await client.GetAsync(url, Ct))).GetProperty("fileId").GetGuid().ShouldBe(first.GetProperty("id").GetGuid());
        await using var after = _h.Factory.CreateDbContext();
        (await after.Files.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task FIL_U_010_The_download_audit_names_the_user_or_gives_the_id_of_one_that_is_gone()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        var user = new FileHttpTests.FakeUser();
        var urls = _app.Services.GetRequiredService<FileUrlService>();
        using var anonymous = _app.GetTestServer().CreateClient();
        using var client = Client();
        _names.All = "Amal Admin";

        (await client.GetAsync($"/api/v1/files/{file.Id.Value}/content", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _names.All = null;
        (await anonymous.GetAsync((await urls.CreateSignedUrlAsync(file.Id, user, TimeSpan.FromMinutes(1), null, Ct)).Value, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        _h.Audit.Records.Select(r => r.Actor.DisplayName).ShouldBe(["Amal Admin", user.UserId.Value.ToString("D")]);
    }

    [Fact]
    public async Task FIL_U_009_A_cancelled_upload_frees_its_reservation_and_a_finished_one_keeps_its_file()
    {
        using var client = Client();
        using var stranger = Client();
        async Task<string> SessionAsync(long size) => "/api/v1/files/uploads/"
            + (await JsonAsync(await client.PostAsJsonAsync("/api/v1/files/uploads", new { name = "a.png", category = Plan, size }, Ct))).GetProperty("uploadId").GetGuid();
        var url = await SessionAsync(100);
        var content = new ByteArrayContent(Png(100));
        content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 100);
        (await client.PutAsync(url, content, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await stranger.DeleteAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await using (var db = _h.Factory.CreateDbContext())
        {
            await db.Uploads.ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, true), Ct);
        }

        var running = await client.DeleteAsync(url, Ct);
        (await JsonAsync(running)).GetProperty("code").GetString().ShouldBe(FileErrors.UploadCompleting);
        await using (var db = _h.Factory.CreateDbContext())
        {
            await db.Uploads.ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, false), Ct);
        }

        (await client.DeleteAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        Directory.GetFiles(Path.Combine(_h.Directory, "uploads")).ShouldBeEmpty();

        var finished = await SessionAsync(100);
        var again = new ByteArrayContent(Png(100));
        again.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 100);
        await client.PutAsync(finished, again, Ct);
        var file = (await JsonAsync(await client.PostAsync(finished + "/complete", null, Ct))).GetProperty("id").GetGuid();
        (await client.DeleteAsync(finished, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _h.Store.GetInfoAsync(FileId.From(file), Ct)).IsSuccess.ShouldBeTrue();
        File.Exists(_h.BlobPath(Hash(Png(100)))).ShouldBeTrue();
    }

    private HttpClient Client()
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Issue());
        return client;
    }

    private static MultipartFormDataContent Form(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new MultipartFormDataContent { { content, "file", "plan.png" } };
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);

    private sealed class Policy(string category) : IFileAccessPolicy
    {
        public bool Allow { get; set; } = true;

        public string Category => category;

        public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(Allow);

        public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(Allow);

        public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(Allow);
    }

    private sealed class Tokens : ITokenService
    {
        private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

        public string Issue()
        {
            var token = "tok-" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            lock (_issued)
            {
                _issued[token] = new AccessTokenClaims(UserId.New(), SessionId.New(), ClientKind.Desktop, null, false, "en", "urn:test", "watchpoint",
                    now.AddMinutes(-1), now.AddHours(1), token);
            }

            return token;
        }

        public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

        public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt)
        {
            lock (_issued)
            {
                return Task.FromResult(_issued.TryGetValue(jwt, out var claims) ? Result.Success(claims) : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
            }
        }
    }

    private sealed class Names : IUserNames
    {
        public string? All { get; set; }

        public string? NameOf(UserId? id) => All;
    }

    private sealed class NoSessions : ISessionRegistry
    {
        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }
    }
}
