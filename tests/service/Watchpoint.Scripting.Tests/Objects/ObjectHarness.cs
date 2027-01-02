using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>The published scripts in memory.</summary>
internal sealed class FakeScripts : IScriptStore
{
    private readonly ConcurrentDictionary<Guid, ScriptRecord> _rows = new();

    public int Reads { get; private set; }

    public List<EndpointRecord> Endpoints { get; } = [];

    public ScriptWrite? Written { get; private set; }

    /// <summary>Gets or sets what writing fails with.</summary>
    public Exception? WriteFault { get; set; }

    /// <summary>Gets or sets what reading fails with.</summary>
    public Exception? Fault { get; set; }

    public void Put(Guid id, string key, long version, string code, bool enabled = true, DateTimeOffset publishedAt = default) => _rows[id] = new ScriptRecord
    {
        Id = id,
        Key = key,
        Version = version,
        PublishedAt = publishedAt,
        Document = JsonSerializer.Serialize(new { key, enabled, identity = Guid.NewGuid(), entry = "main.js", files = new Dictionary<string, string> { ["main.js"] = code } }),
    };

    /// <summary>Puts a document as it is.</summary>
    public void Put(Guid id, string key, object document) => _rows[id] = new ScriptRecord { Id = id, Key = key, Version = 1, PublishedAt = default, Document = JsonSerializer.Serialize(document) };

    public void Remove(Guid id) => _rows.TryRemove(id, out _);

    public Task<IReadOnlyList<ScriptRecord>> ListAsync(CancellationToken ct)
    {
        Reads++;
        return Fault is { } fault ? throw fault : Task.FromResult<IReadOnlyList<ScriptRecord>>([.. _rows.Values]);
    }

    public Task<ScriptRecord?> FindByKeyAsync(string key, CancellationToken ct) => Task.FromResult(_rows.Values.FirstOrDefault(r => r.Key == key));

    public Task<ScriptRecord?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(id));

    public Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct) => Task.FromResult(_rows.Values.Any(r => r.Key == key && !except.Contains(r.Id)));

    public Task<IReadOnlyList<EndpointRecord>> ListEndpointsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<EndpointRecord>>([.. Endpoints]);

    public Task WriteAsync(ScriptWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        Written = write;
        return WriteFault is { } fault ? throw fault : Task.CompletedTask;
    }
}

/// <summary>Who may let whom act.</summary>
internal sealed class FakeDelegation : IRightsDelegation
{
    public HashSet<UserId> Trusted { get; } = [];

    public DelegationRefusal? Check(UserId actor, UserId identity) => Trusted.Contains(actor) ? null : new DelegationRefusal(PermissionCode.FromTrusted("commands.openable.open"), "missing");
}

internal sealed class FakeLicence : IScriptingLicence
{
    public bool IsScriptingLicensed { get; set; } = true;
}

/// <summary>The kinds that rules name.</summary>
internal sealed class FakeEventUses : IEventKindUses
{
    public Dictionary<string, ObjectUse> Users { get; } = [];

    public IReadOnlyList<ObjectUse> UsersOf(IReadOnlySet<string> kinds, IReadOnlyCollection<DraftEntry> draft) =>
        [.. Users.Where(u => kinds.Contains(u.Key) && !draft.Any(e => e.Ref.Id == u.Value.Id)).Select(u => u.Value)];
}

/// <summary>A draft as the checks see it.</summary>
internal sealed class View(UserId? actor, params DraftEntry[] entries) : IDraftView
{
    public UserId? Actor => actor;

    public IReadOnlyCollection<DraftEntry> Entries => entries;

    public static DraftEntry Entry(Guid id, object document, EntryOperation operation = EntryOperation.Create, string type = ScriptDocuments.Type) =>
        new(Guid.NewGuid(), new ConfigObjectRef(type, id), operation, null, JsonSerializer.SerializeToElement(document), DateTimeOffset.UnixEpoch);

    public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
}
