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
using Watchpoint.Kernel.Paging;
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
    private readonly Sessions _sessions;
    private readonly Users _users = new();
    private WebApplication _app = null!;

    public FileApiTests() => _sessions = new Sessions(_h.Clock);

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
        services.AddSingleton<ISessionRegistry>(_sessions);
        services.AddSingleton<IAuditSink>(_h.Audit);
        services.AddSingleton<IUserNames>(_names);
        services.AddSingleton<IUserDirectory>(_users);
        services.AddSingleton<IFileCategories>(_h.Categories);
        services.AddSingleton<IFileStore>(_h.Store);
        services.AddSingleton<IFileReferences>(_h.Store);
        services.AddSingleton(_h.Store);
        services.AddSingleton<IFileAccessPolicy>(_policy);
        services.AddSingleton<IFileAccessPolicy>(_secretPolicy);
        services.AddSingleton<ISecretVault, FileHttpTests.FakeVault>();
        services.AddSingleton<FilesMetrics>();
        services.AddSingleton<DownloadAudit>();
        services.AddSingleton<DownloadTickets>();
        services.AddSingleton<DownloadUsers>();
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

    private static async Task<(HttpStatusCode Status, byte[] Body, string? Code)> LoadAsync(HttpClient client, string url, long? from = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (from is { } first)
        {
            request.Headers.Range = new RangeHeaderValue(first, null);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct), response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ? null : (await JsonAsync(response)).GetProperty("code").GetString());
    }

    private static async Task<string> TicketAsync(HttpClient client, FileInfo file)
    {
        using var response = await client.PostAsync($"/api/v1/files/{file.Id.Value}/ticket", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        return (await JsonAsync(response)).GetProperty("url").GetString()!;
    }

    [Fact]
    public async Task FIL_U_053_A_ticket_begins_one_download_and_goes_on_after_a_cut()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        var other = await _h.PutAsync(Png(41), NewPng(category: Secret));
        using var client = Client();
        using var browser = _app.GetTestServer().CreateClient();
        var url = await TicketAsync(client, file);

        (await LoadAsync(browser, url.Replace(file.Id.Value.ToString("D"), other.Id.Value.ToString("D"), StringComparison.Ordinal))).Code.ShouldBe(FileErrors.InvalidSignature);
        var whole = await LoadAsync(browser, url);
        (whole.Status, whole.Body.Length).ShouldBe((HttpStatusCode.OK, 40));
        _h.Audit.Records.ShouldHaveSingleItem().Action.Value.ShouldBe("files.downloaded");

        // Once: from the beginning it needs a new ticket. The rest of a download that was cut does not.
        (await LoadAsync(browser, url)).Code.ShouldBe(FileErrors.InvalidSignature);
        (await LoadAsync(browser, url, 0)).Code.ShouldBe(FileErrors.InvalidSignature);
        var rest = await LoadAsync(browser, url, 30);
        rest.Status.ShouldBe(HttpStatusCode.PartialContent);
        rest.Body.ShouldBe(Png()[30..]);

        // The time counts from the last byte.
        _h.Clock.Advance(DownloadTickets.Rest - TimeSpan.FromSeconds(1));
        (await LoadAsync(browser, url, 30)).Status.ShouldBe(HttpStatusCode.PartialContent);
        _h.Clock.Advance(DownloadTickets.Rest - TimeSpan.FromSeconds(1));
        (await LoadAsync(browser, url, 30)).Status.ShouldBe(HttpStatusCode.PartialContent);
        _h.Clock.Advance(DownloadTickets.Rest);
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.UrlExpired);

        var late = await TicketAsync(client, file);
        _h.Clock.Advance(DownloadTickets.Life);
        (await LoadAsync(browser, late)).Code.ShouldBe(FileErrors.UrlExpired);
    }

    [Fact]
    public async Task FIL_U_054_A_ticket_ends_with_the_session_and_the_right()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        using var client = Client();
        using var browser = _app.GetTestServer().CreateClient();
        var url = await TicketAsync(client, file);
        (await LoadAsync(browser, url)).Status.ShouldBe(HttpStatusCode.OK);

        _secretPolicy.Allow = false;
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.FileNotFound);
        (await client.PostAsync($"/api/v1/files/{file.Id.Value}/ticket", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await browser.PostAsync($"/api/v1/files/{file.Id.Value}/ticket", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _secretPolicy.Allow = true;
        (await LoadAsync(browser, url, 30)).Status.ShouldBe(HttpStatusCode.PartialContent);

        _sessions.Revoked = true;
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.UrlExpired);
        _sessions.Revoked = false;
        _sessions.Until = _h.Clock.GetUtcNow();
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.UrlExpired);
    }

    [Fact]
    public async Task FIL_U_054_What_somebody_was_when_they_asked_for_a_ticket_does_not_count_later()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        using var client = Client(administrator: true);
        using var browser = _app.GetTestServer().CreateClient();
        _secretPolicy.OnlyAdministrators = true;
        _users.Administrator = true;
        var url = await TicketAsync(client, file);
        (await LoadAsync(browser, url)).Status.ShouldBe(HttpStatusCode.OK);

        _users.Administrator = false;
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.FileNotFound);
        _users.Administrator = true;
        (await LoadAsync(browser, url, 30)).Status.ShouldBe(HttpStatusCode.PartialContent);
        _users.Enabled = false;
        (await LoadAsync(browser, url, 30)).Code.ShouldBe(FileErrors.UrlExpired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30L)]
    public async Task FIL_U_055_Without_a_good_ticket_nobody_hears_whether_a_file_exists(long? from)
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        using var client = Client();
        using var browser = _app.GetTestServer().CreateClient();
        var ticket = (await TicketAsync(client, file)).Split("ticket=")[1];
        var other = await _h.PutAsync(Png(41), NewPng(category: Secret));

        foreach (var bad in new[] { "x", new string('A', 43), ticket })
        {
            var there = await LoadAsync(browser, $"/api/v1/files/{other.Id.Value}/content?ticket={bad}", from);
            var absent = await LoadAsync(browser, $"/api/v1/files/{Guid.CreateVersion7()}/content?ticket={bad}", from);
            there.Code.ShouldBe(FileErrors.InvalidSignature);
            (absent.Status, absent.Code).ShouldBe((there.Status, there.Code));
        }
    }

    [Fact]
    public void FIL_U_053_A_ticket_is_for_one_address_and_waits_while_something_is_sent()
    {
        var tickets = new DownloadTickets(_h.Clock);
        var grant = new DownloadGrant(FileId.New(), Holder(), "10.0.0.1");
        var ticket = tickets.Issue(grant).Value.Ticket;

        tickets.Use(ticket, grant.File, "10.0.0.2", goesOn: false).Error.Code.Value.ShouldBe(FileErrors.InvalidSignature);
        var first = tickets.Use(ticket, grant.File, "10.0.0.1", goesOn: false).Value;
        first.Grant.ShouldBe(grant);
        first.Sent();

        // A slow download takes longer than any limit; the cut of its connection may not be known yet when it goes on.
        _h.Clock.Advance(TimeSpan.FromHours(3));
        tickets.Issue(grant);
        tickets.Use(ticket, grant.File, "10.0.0.1", goesOn: true).Value.Dispose();
        first.Dispose();
        first.Dispose();
        _h.Clock.Advance(DownloadTickets.Rest);
        tickets.Use(ticket, grant.File, "10.0.0.1", goesOn: true).Error.Code.Value.ShouldBe(FileErrors.UrlExpired);
    }

    [Fact]
    public void FIL_U_055_A_person_has_a_limited_number_of_tickets()
    {
        var tickets = new DownloadTickets(_h.Clock);
        var grant = new DownloadGrant(FileId.New(), Holder(), "10.0.0.1");
        var given = new List<string>();
        for (var i = 0; i <= DownloadTickets.MaxPerUser; i++)
        {
            given.Add(tickets.Issue(grant).Value.Ticket);
            _h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        // The oldest made room; those that send are never taken away.
        tickets.Use(given[0], grant.File, "10.0.0.1", goesOn: false).IsSuccess.ShouldBeFalse();
        var running = given.Skip(1).Select(t => tickets.Use(t, grant.File, "10.0.0.1", goesOn: false).Value).ToList();
        tickets.Issue(grant).Error.Code.Value.ShouldBe(FileErrors.DownloadTooMany);
        tickets.Issue(grant with { User = Holder() }).IsSuccess.ShouldBeTrue();
        running[3].Dispose();
        tickets.Issue(grant).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_055_A_request_that_is_refused_does_not_use_a_ticket_up()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Secret));
        using var client = Client();
        using var browser = _app.GetTestServer().CreateClient();
        var url = await TicketAsync(client, file);

        using var head = new HttpRequestMessage(HttpMethod.Head, url);
        (await browser.SendAsync(head, Ct)).IsSuccessStatusCode.ShouldBeFalse();
        _secretPolicy.Allow = false;
        (await LoadAsync(browser, url)).Code.ShouldBe(FileErrors.FileNotFound);
        _secretPolicy.Allow = true;
        (await LoadAsync(browser, url, 4000)).Status.ShouldBe(HttpStatusCode.RequestedRangeNotSatisfiable);

        // A picture as well: it is there to be saved, never shown.
        using var saved = await browser.GetAsync(url + "&disposition=inline", Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        saved.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        saved.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await LoadAsync(browser, url)).Code.ShouldBe(FileErrors.InvalidSignature);
    }

    private static DownloadHolder Holder() => new(UserId.New(), SessionId.New(), ClientKind.Desktop, null);

    private HttpClient Client(bool administrator = false)
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Issue(administrator));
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

        public bool OnlyAdministrators { get; set; }

        public string Category => category;

        public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(Allow);

        public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(Allow && (!OnlyAdministrators || user.IsAdministrator));

        public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(Allow);
    }

    private sealed class Tokens : ITokenService
    {
        private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

        public string Issue(bool administrator = false)
        {
            var token = "tok-" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            lock (_issued)
            {
                _issued[token] = new AccessTokenClaims(UserId.New(), SessionId.New(), ClientKind.Desktop, null, administrator, "en", "urn:test", "watchpoint",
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

    private sealed class Sessions(TimeProvider time) : ISessionRegistry
    {
        public bool Revoked { get; set; }

        public DateTimeOffset Until { get; set; } = time.GetUtcNow().AddHours(1);

        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) =>
            Task.FromResult(Result.Success(new Session(id, default, ClientKind.Desktop, "test", null, null, null, null, Until.AddHours(-2), Until.AddHours(-1), Until, null, null)));

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => Revoked;

        public void Touch(SessionId id)
        {
        }
    }

    private sealed class Users : IUserDirectory
    {
        public event EventHandler<UserChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public bool Enabled { get; set; } = true;

        public bool Administrator { get; set; }

        public Result<User> Get(UserId id) => new User(id, "u", "U", null, null, "en", null, UserKind.Person, Enabled, Administrator, AuthSource.Local, null, null, null, null,
            new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.NotRequired, null, false, null, null, 1);

        public Result<User> FindByLogin(string login) => throw new NotSupportedException();

        public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
    }
}
