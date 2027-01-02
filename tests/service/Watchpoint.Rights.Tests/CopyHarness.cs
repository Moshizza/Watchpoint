using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Drift;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Groups;

namespace Watchpoint.Rights.Tests;

/// <summary>The rights copy, drift and escalation guard wired to fakes of IDN and CFG (publishes go through the real applier).</summary>
internal sealed class CopyHarness : IDisposable
{
    public CopyHarness()
    {
        H = new Harness();
        Audit = new RecordingAudit();
        Changes = new RightsAudit(H.Time, NullLogger<RightsAudit>.Instance, Audit);
        Directory = new FakeCopyDirectory(H.Users);
        Guard = new EscalationGuard(H.Store, H.Users, H.Catalogue, H.Evaluator, H.Time, NullLogger<EscalationGuard>.Instance);
        Groups = new UserGroupService(H.Persistence, H.Evaluator, new NoBulk(), H.Time, audit: Changes);
        Applier = new RightsConfigApplier(H.Store, Groups, H.Persistence, Guard, H.Time, () => Versions, audit: Changes);
        Versions = new FakeVersions(H.Time);
        QuickEdit = new FakeQuickEdit(Applier, Versions);
        Copy = new RightsCopyService(H.Store, Directory, Groups, H.Catalogue, H.Registry, Guard, H.Persistence, () => QuickEdit, () => Versions, Audit, H.Time,
            NullLogger<RightsCopyService>.Instance, changes: Changes);
        Drift = new DriftService(H.Store, Copy, H.Registry);
        Admin = NewUser("admin", admin: true);
        Actor = NewUser("actor");
        H.Store.SetCommitted([(Actor, [Harness.Grant(Actor, "config.rights.edit"), Harness.Grant(Actor, "config.users.edit"), Harness.Grant(Actor, "operate.*"),
            Harness.Grant(Actor, "alarms.*")])]);
    }

    public Harness H { get; }

    public FakeCopyDirectory Directory { get; }

    public EscalationGuard Guard { get; }

    public UserGroupService Groups { get; }

    public RightsConfigApplier Applier { get; }

    public FakeVersions Versions { get; }

    public FakeQuickEdit QuickEdit { get; }

    public RecordingAudit Audit { get; }

    public RightsAudit Changes { get; }

    public RightsCopyService Copy { get; }

    public DriftService Drift { get; }

    public UserId Admin { get; }

    public UserId Actor { get; }

    public static CancellationToken Ct => CancellationToken.None;

    public UserId NewUser(string name, UserKind kind = UserKind.Person, bool admin = false, bool enabled = true)
    {
        var id = UserId.New();
        Directory.Set(new CopyUser(id, name, kind, enabled, admin, new HashSet<ClientKind> { ClientKind.Desktop }, [], SessionPolicy.Default, "en", MfaPolicy.Inherit, 1));
        return id;
    }

    public UserId Template(string name, params string[] permissions) => TemplateWith(name, [.. permissions.Select(p => (p, (GrantScope?)null))]);

    public UserId TemplateWith(string name, params (string Permission, GrantScope? Scope)[] grants)
    {
        var id = NewUser(name, UserKind.Template);
        IReadOnlyList<RightGrant> given = [.. grants.Select(g => Harness.Grant(id, g.Permission, g.Scope))];
        _ = H.Persistence.SaveGrantsAsync(id, given, Ct); // in memory: done at once
        H.Store.SetCommitted([(id, given)]);
        return id;
    }

    public IReadOnlyList<RightGrant> GrantsOf(UserId user) => H.Store.GetGrants(user);

    public static CopyRequest Request(UserId source, IReadOnlyList<UserId>? users = null, IReadOnlyList<UserGroupId>? groups = null, CopyMode mode = CopyMode.Replace,
        CopyWhat what = CopyWhat.Grants, IReadOnlyList<ScopeMapping>? mappings = null, CopyExclusions? exclusions = null) =>
        new(source, users ?? [], groups ?? [], what, mode, mappings ?? [], exclusions ?? CopyExclusions.Default, null);

    public async Task<CopyPreview> PreviewAsync(CopyRequest request, UserId? actor = null) =>
        (await Copy.PreviewAsync(request, actor ?? Actor, Ct)).Value;

    public async Task<CopyOperation> CopyAsync(CopyRequest request, UserId? actor = null)
    {
        var preview = await PreviewAsync(request, actor);
        return (await Copy.ApplyAsync(preview.PreviewId, actor ?? Actor, null, Ct)).Value;
    }

    public async Task<UserGroupId> GroupAsync(params UserId[] members) =>
        (await Groups.CreateAsync(LocalizedName.Of("g"), null, members, [], Admin, Ct)).Value.Id;

    public void Dispose()
    {
        Copy.Dispose();
        H.Dispose();
    }

    private sealed class NoBulk : IUserBulkActions
    {
        public Task<Result> RunAsync(UserId user, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct) => Task.FromResult(Result.Success());
    }
}

/// <summary>The IDN users as seen by the rights copy; also feeds the evaluator's user facts.</summary>
internal sealed class FakeCopyDirectory(FakeUsers users) : ICopyDirectory
{
    private readonly Dictionary<UserId, CopyUser> _users = [];

    public List<(UserId User, UserUpdate Update)> Updates { get; } = [];

    /// <summary>Gets the errors the next updates fail with, in order (then they succeed).</summary>
    public Queue<Error> Failures { get; } = new();

    public void Set(CopyUser user)
    {
        _users[user.Id] = user;
        users.Set(user.Id, new RightsUser(user.Kind, user.Enabled, user.Administrator, null, null));
    }

    public void Delete(UserId id)
    {
        _users.Remove(id);
        users.Delete(id);
    }

    public CopyUser? Find(UserId id) => _users.GetValueOrDefault(id);

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, UserId actor, CancellationToken ct)
    {
        var u = _users[id];
        if (Failures.TryDequeue(out var failure))
        {
            return Task.FromResult<Result>(failure);
        }

        if (u.Version != expectedVersion)
        {
            return Task.FromResult<Result>(CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), u.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        Updates.Add((id, update));
        Set(u with
        {
            AllowedClients = update.AllowedClients ?? u.AllowedClients,
            Workstations = update.AllowedWorkstations ?? u.Workstations,
            SessionPolicy = update.SessionPolicy ?? u.SessionPolicy,
            Language = update.Language ?? u.Language,
            Mfa = update.Mfa ?? u.Mfa,
            Version = u.Version + 1,
        });
        return Task.FromResult(Result.Success());
    }
}

/// <summary>The CFG quick edit: publishes through the real <see cref="RightsConfigApplier"/> and records one version per call.</summary>
internal sealed class FakeQuickEdit(RightsConfigApplier applier, FakeVersions versions) : IQuickEdit
{
    public List<(IReadOnlyList<EntryRequest> Entries, UserId Actor, string? Comment)> Calls { get; } = [];

    public bool RequireApproval { get; set; }

    public async Task<Result<QuickEditResult>> ApplyAsync(IReadOnlyList<EntryRequest> entries, UserId actor, string? comment, CancellationToken ct)
    {
        Calls.Add((entries, actor, comment));
        var draft = DraftId.New();
        if (RequireApproval)
        {
            return new QuickEditResult(QuickEditStatus.AwaitingApproval, draft, null, []);
        }

        var version = versions.Next;
        var context = new ConfigApplyContext(actor, ChangeSetId.New(), version, comment);
        var draftEntries = entries.Select(e => new DraftEntry(Guid.NewGuid(), e.Ref, e.Operation, e.BaseVersion, e.Content, DateTimeOffset.UnixEpoch)).ToList();
        var prepared = await applier.PrepareApplyAsync(draftEntries, null!, null!, context, ct);
        if (!prepared.TryGetValue(out var applied, out var error))
        {
            return error;
        }

        await applier.CompleteApplyAsync(applied, context, ct);
        versions.Add(version, actor, draft, applied);
        return new QuickEditResult(QuickEditStatus.Published, draft, version, []);
    }
}

/// <summary>The versions written by <see cref="FakeQuickEdit"/>.</summary>
internal sealed class FakeVersions(TimeProvider time) : IVersionService
{
    private readonly Dictionary<long, ConfigVersionDetail> _versions = [];

    public long Next => _versions.Count + 1;

    public void Add(long version, UserId actor, DraftId draft, IReadOnlyList<AppliedEntry> entries) =>
        _versions[version] = new ConfigVersionDetail(new ConfigVersion(version, time.GetUtcNow(), actor, null, draft, new Dictionary<string, int>()), entries, []);

    public void Append(long version, AppliedEntry entry) => _versions[version] = _versions[version] with { Entries = [.. _versions[version].Entries, entry] };

    public Task<Page<ConfigVersion>> ListAsync(VersionQuery query, PageRequest page, CancellationToken ct) => Task.FromResult(new Page<ConfigVersion>(
        [.. _versions.Values.Where(v => v.Entries.Any(e => e.Ref.Type == query.Type && e.Ref.Id == query.ObjectId)).Select(v => v.Version).OrderByDescending(v => v.Version)], null));

    public Task<Result<ConfigVersionDetail>> GetAsync(long version, CancellationToken ct) =>
        Task.FromResult(_versions.TryGetValue(version, out var v) ? v : (Result<ConfigVersionDetail>)Error.NotFound("config.version.not_found"));

    public Task<Result<DraftId>> CreateRollbackDraftAsync(long version, UserId actor, bool restore, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<JsonElement>> GetObjectAtVersionAsync(ConfigObjectRef obj, long version, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Records the audit records (AUD sink).</summary>
internal sealed class RecordingAudit : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    public bool Fails { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Fails)
        {
            throw new IOException("the file cannot be written");
        }

        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}
