using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>The users 1 to 30, who may see alarms, and the rights of now.</summary>
internal sealed class People : IUserDirectory, IPermissionEvaluator
{
    public event EventHandler<UserChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public Dictionary<UserId, HashSet<string>> Rights { get; } = Enumerable.Range(1, 30).ToDictionary(n => TestIds.User(n), _ => new HashSet<string> { "alarms.view" });

    public HashSet<UserId> Disabled { get; } = [];

    public Reader Reader(int user) => new([.. Rights[TestIds.User(user)]]) { UserId = TestIds.User(user) };

    /// <summary>Somebody who does not exist.</summary>
    public static UserId Unknown { get; } = TestIds.User(77);

    public Result<User> Get(UserId id) => id == Unknown ? Error.NotFound("identity.user.not_found") : new User(id, "u", "U", null, null, "en", null, UserKind.Person, !Disabled.Contains(id), false, AuthSource.Local, null, null, null, null, new HashSet<ClientKind>(), [],
        SessionPolicy.Default, MfaPolicy.NotRequired, null, false, null, null, 1);

    public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Rights[user.UserId].Contains(permission.Value));

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);

    public Result<User> FindByLogin(string login) => throw new NotSupportedException();

    public Page<User> Query(UserQuery query, PageRequest page) => new([.. Rights.Keys.Where(id => !Disabled.Contains(id)).Select(id => Get(id).ShouldBeSuccess())], null);

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class Jobs : IJobRegistry, IJobProgress
{
    public List<Task<Result<JsonElement?>>> Work { get; } = [];

    public JobInfo Start(string kind, UserId owner, Func<IJobProgress, CancellationToken, Task<Result<JsonElement?>>> work)
    {
        Work.Add(work(this, CancellationToken.None));
        return new JobInfo(Guid.CreateVersion7(), kind, owner, JobStatus.Running, 0, null, null, null, R.Now, null);
    }

    public void Report(int percent, string? messageKey = null) => percent.ShouldBeInRange(0, 100);

    public JobInfo? Find(Guid id) => throw new NotSupportedException();

    public bool Cancel(Guid id) => throw new NotSupportedException();

    public IDisposable Observe(Action<JobInfo> observer) => throw new NotSupportedException();
}

internal sealed class Files : IFileStore
{
    public List<(FileInfo Info, NewFile New, byte[] Content)> Stored { get; } = [];

    /// <summary>What every file says to have, when not its own size.</summary>
    public long? Size { get; set; }

    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory, ct);
        var info = new FileInfo(FileId.From(Guid.CreateVersion7()), file.Name, file.ContentType!, memory.Length, "0", new FileCategory(file.Category, "Reports", 1, new HashSet<string>()), file.CreatedBy, file.CreatedByModule,
            R.Now, null, file.Metadata!, FileState.Available);
        Stored.Add((info, file, memory.ToArray()));
        return info;
    }

    public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct) =>
        Task.FromResult<Result<FileInfo>>(Stored.Select(f => f.Info).FirstOrDefault(f => f.Id == id) is { } found ? found with { Size = Size ?? found.Size } : Error.NotFound("files.not_found"));

    public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct)
    {
        var (info, _, content) = Stored.Single(f => f.Info.Id == id);
        return Task.FromResult<Result<FileContent>>(new FileContent(info, new MemoryStream(content), 0, content.Length));
    }

    public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>NOT: keeps what it was asked to send; a request with a known id is not sent again.</summary>
internal sealed class Outbox : INotificationService
{
    public List<NotificationRequest> Sent { get; } = [];

    /// <summary>What throws instead, for a request.</summary>
    public Func<NotificationRequest, bool> Down { get; set; } = _ => false;

    /// <summary>The contacts without a way to reach them.</summary>
    public bool NoChannel { get; set; }

    public Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct)
    {
        if (Down(request))
        {
            throw new IOException("away");
        }

        var id = request.Id.ShouldNotBeNull();
        if (Sent.Any(s => s.Id == id))
        {
            return Task.FromResult<Result<NotificationTicket>>(new NotificationTicket(id, 0, Duplicate: true));
        }

        Sent.Add(request);
        return Task.FromResult<Result<NotificationTicket>>(new NotificationTicket(id, NoChannel ? 0 : request.Recipients.Count));
    }

    public Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The external contacts: with an address, except <see cref="NoEmail"/>.</summary>
internal sealed class Contacts : IExternalContacts
{
    public static readonly Guid Insurer = TestIds.User(201).Value;

    public static readonly Guid Landlord = TestIds.User(202).Value;

    public static readonly Guid NoEmail = TestIds.User(203).Value;

    public HashSet<Guid> Known { get; } = [Insurer, Landlord, NoEmail];

    public Task<Result<ExternalContact>> GetAsync(ContactId id, CancellationToken ct) =>
        Task.FromResult<Result<ExternalContact>>(Known.Contains(id.Value) ? Contact(id.Value) : Error.NotFound("notifications.contact.not_found"));

    public Task<IReadOnlyList<ExternalContact>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ExternalContact>>([.. Known.Select(Contact)]);

    private static ExternalContact Contact(Guid id) =>
        new(new ContactId(id), id == Insurer ? "Émile, insurer" : id == Landlord ? "Landlord" : "Nobody", id == NoEmail ? null : "office@site.test", null, "fr", null, [ChannelKind.Sms], null, 1);
}
