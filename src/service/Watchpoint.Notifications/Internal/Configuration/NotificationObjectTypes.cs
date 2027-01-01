using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Notifications.Internal.Configuration;

/// <summary>The stored form of a template override (CFG <c>notifications.template</c>).</summary>
internal sealed record TemplateDocument(string Key, string Kind, ChannelKind Channel, string Culture, string? Subject, string Body, TemplateFormat Format)
{
    public NotificationTemplate ToTemplate(long version) => new(Key, new NotificationKind(Kind), Channel, Culture, Subject, Body, Format, version);

    public static TemplateDocument Of(NotificationTemplate t) => new(t.Key, t.Kind.Value, t.Channel, t.Culture, t.Subject, t.Body, t.Format);
}

/// <summary>
/// The CFG object types of the module (spec NOT §5, §6.1, §7.1): <c>notifications.channel</c>, <c>notifications.template</c>,
/// <c>notifications.contact</c>, <c>notifications.roster</c>; permissions <c>config.notifications.view</c>/<c>edit</c> and <c>config.publish</c>.
/// </summary>
internal abstract class NotificationObjectType(string type, NotificationConfigStore store) : IConfigurableObjectType
{
    public const string ModuleName = "Notifications";
    public const string ChannelType = "notifications.channel";
    public const string TemplateType = "notifications.template";
    public const string ContactType = "notifications.contact";
    public const string RosterType = "notifications.roster";
    public const string ViewPermission = "config.notifications.view";
    public const string EditPermission = "config.notifications.edit";

    public string Type => type;

    public string Module => ModuleName;

    public bool SupportsSoftLock => false;

    public bool Tabular => false;

    public JsonElement? Schema => null;

    public virtual bool IsPerson => false;

    protected NotificationConfigStore Store => store;

    public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access switch
    {
        ConfigAccess.View => ViewPermission,
        ConfigAccess.Edit => EditPermission,
        _ => "config.publish",
    });

    public async Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
        (await DocumentsAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Ref.Id == id);

    public async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. (await DocumentsAsync(ct).ConfigureAwait(false)).Where(d => ids.Contains(d.Ref.Id))];

    public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var document in (await DocumentsAsync(ct).ConfigureAwait(false)).Take(query?.Take ?? int.MaxValue))
        {
            yield return document;
        }
    }

    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Operation == EntryOperation.Delete)
        {
            return [.. (await CheckDeleteAsync(entry.Ref.Id, draft, ct).ConfigureAwait(false)).Select(p => Problem(p.Code, p.Path, p.Reason))];
        }

        if (entry.Content is not { } content)
        {
            return [Problem(ConfigurationErrors.EntryInvalid, null, "missing")];
        }

        try
        {
            return [.. (await CheckAsync(entry.Ref.Id, content, draft, ct).ConfigureAwait(false)).Select(p => Problem(p.Code, p.Path, p.Reason))];
        }
        catch (JsonException)
        {
            return [Problem(ConfigurationErrors.EntryInvalid, null, "content_invalid")];
        }
    }

    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

    public JsonElement Respell(JsonElement content) => DocumentSpelling.Take(content, Write);

    /// <summary>Writes a published entry in the publish transaction.</summary>
    public abstract Task WriteAsync(NotificationsDbContext db, DraftEntry entry, CancellationToken ct);

    /// <summary>Reads a document and writes it again.</summary>
    protected abstract JsonElement Write(JsonElement content);

    protected abstract Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct);

    protected abstract Task<IReadOnlyList<DocumentProblem>> CheckAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct);

    protected virtual Task<IReadOnlyList<DocumentProblem>> CheckDeleteAsync(Guid id, IDraftView draft, CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentProblem>>([]);

    private static Problem Problem(string code, string? path, string reason) =>
        new(ProblemSeverity.Error, code, new Dictionary<string, object?> { ["reason"] = reason }, null, path, []);
}

internal sealed class ChannelObjectType(NotificationConfigStore store, ChannelValidator validator) : NotificationObjectType(ChannelType, store)
{
    public override async Task WriteAsync(NotificationsDbContext db, DraftEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Ref.Id;
        var row = await db.Channels.AsTracking().FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);
        if (entry.Operation == EntryOperation.Delete)
        {
            if (row is not null)
            {
                db.Channels.Remove(row);
            }

            return;
        }

        var document = NotificationsJson.Deserialize<ChannelDocument>(entry.Content!.Value)!;
        if (row is null)
        {
            row = new ChannelRecord { Id = id };
            db.Channels.Add(row);
        }

        row.InstanceId = document.InstanceId;
        row.Kind = (short)document.Kind;
        row.Document = NotificationsJson.Serialize(document);
        row.RowVersion++;
    }

    protected override JsonElement Write(JsonElement content) => NotificationsJson.ToElement(NotificationsJson.Deserialize<ChannelDocument>(content)!);

    protected override async Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct) =>
        [.. (await Store.GetAsync(ct).ConfigureAwait(false)).Channels.Values.Select(c =>
            new ConfigDocument(new ConfigObjectRef(ChannelType, c.Id), c.Version, NotificationsJson.ToElement(c.Document)))];

    protected override async Task<IReadOnlyList<DocumentProblem>> CheckAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct)
    {
        var document = NotificationsJson.Deserialize<ChannelDocument>(content);
        var problems = (await validator.ValidateAsync(document, ct).ConfigureAwait(false)).ToList();
        if (document is null)
        {
            return problems;
        }

        var stored = (await Store.GetAsync(ct).ConfigureAwait(false)).Channels;
        if (stored.TryGetValue(document.InstanceId ?? string.Empty, out var other) && other.Id != id)
        {
            problems.Add(new DocumentProblem("/instanceId", NotificationErrors.ChannelInvalid, "duplicate"));
        }

        problems.AddRange(ChannelSecrets.AskAgain(stored.Values.FirstOrDefault(c => c.Id == id)?.Document, document, []));
        problems.AddRange(ModemDesk.AlreadyUsed(document, Others(id, stored.Values, draft)));
        return problems;
    }

    /// <summary>The other channels as the draft leaves them.</summary>
    private static IEnumerable<ChannelDocument> Others(Guid id, IEnumerable<StoredChannel> stored, IDraftView? draft)
    {
        var entries = (draft?.Entries ?? []).Where(e => e.Ref.Type == ChannelType).ToList();
        return stored.Where(c => c.Id != id && !entries.Exists(e => e.Ref.Id == c.Id)).Select(c => c.Document)
            .Concat(entries.Where(e => e.Ref.Id != id && e.Operation != EntryOperation.Delete).Select(Read).OfType<ChannelDocument>());

        static ChannelDocument? Read(DraftEntry entry)
        {
            try
            {
                return entry.Content is { } content ? NotificationsJson.Deserialize<ChannelDocument>(content) : null;
            }
            catch (JsonException)
            {
                return null; // The problem of that entry.
            }
        }
    }
}

internal sealed class TemplateObjectType(NotificationConfigStore store, ITemplateRenderer renderer) : NotificationObjectType(TemplateType, store)
{
    public override async Task WriteAsync(NotificationsDbContext db, DraftEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Ref.Id;
        var row = await db.Templates.AsTracking().FirstOrDefaultAsync(t => t.Id == id, ct).ConfigureAwait(false);
        if (entry.Operation == EntryOperation.Delete)
        {
            if (row is not null)
            {
                db.Templates.Remove(row);
            }

            return;
        }

        var d = NotificationsJson.Deserialize<TemplateDocument>(entry.Content!.Value)!;
        if (row is null)
        {
            row = new TemplateRecord { Id = id };
            db.Templates.Add(row);
        }

        (row.Key, row.Kind, row.Channel, row.Culture, row.Subject, row.Body, row.Format) = (d.Key, d.Kind, (short)d.Channel, d.Culture, d.Subject, d.Body, (short)d.Format);
        row.RowVersion++;
    }

    protected override JsonElement Write(JsonElement content) => NotificationsJson.ToElement(NotificationsJson.Deserialize<TemplateDocument>(content)!);

    protected override async Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct) =>
        [.. (await Store.GetAsync(ct).ConfigureAwait(false)).Templates.Values.Select(t =>
            new ConfigDocument(new ConfigObjectRef(TemplateType, t.Id), t.Template.Version, NotificationsJson.ToElement(TemplateDocument.Of(t.Template))))];

    protected override Task<IReadOnlyList<DocumentProblem>> CheckAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct)
    {
        var d = NotificationsJson.Deserialize<TemplateDocument>(content);
        if (d is null || string.IsNullOrWhiteSpace(d.Key) || !new NotificationKind(d.Kind).IsValid || string.IsNullOrWhiteSpace(d.Culture))
        {
            return Task.FromResult<IReadOnlyList<DocumentProblem>>([new DocumentProblem("/key", NotificationErrors.TemplateInvalid, "missing")]);
        }

        return Task.FromResult<IReadOnlyList<DocumentProblem>>([.. renderer.Validate(d.ToTemplate(0))
            .Select(p => new DocumentProblem("/body", NotificationErrors.TemplateInvalid, p.Reason + ":" + p.Placeholder + "@" + p.Line))]);
    }
}

internal sealed class ContactObjectType(NotificationConfigStore store, RosterService rosters) : NotificationObjectType(ContactType, store)
{
    public override bool IsPerson => true;

    public override async Task WriteAsync(NotificationsDbContext db, DraftEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Ref.Id;
        var row = await db.Contacts.AsTracking().FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);
        if (entry.Operation == EntryOperation.Delete)
        {
            if (row is not null)
            {
                db.Contacts.Remove(row);
            }

            return;
        }

        if (row is null)
        {
            row = new ContactRecord { Id = id };
            db.Contacts.Add(row);
        }

        row.Document = NotificationsJson.Serialize(NotificationsJson.Deserialize<ContactDocument>(entry.Content!.Value)!);
        row.RowVersion++;
    }

    protected override JsonElement Write(JsonElement content) => NotificationsJson.ToElement(NotificationsJson.Deserialize<ContactDocument>(content)!);

    protected override async Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct) =>
        [.. (await Store.GetAsync(ct).ConfigureAwait(false)).Contacts.Values.Select(c => new ConfigDocument(new ConfigObjectRef(ContactType, c.Id.Value), c.Version,
            NotificationsJson.ToElement(new ContactDocument(c.Name, c.Email, c.Phone, c.Language, c.TimeZone, c.PreferredChannels, c.Notes))))];

    protected override Task<IReadOnlyList<DocumentProblem>> CheckAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct) =>
        Task.FromResult(ContactService.Validate(NotificationsJson.Deserialize<ContactDocument>(content)));

    protected override async Task<IReadOnlyList<DocumentProblem>> CheckDeleteAsync(Guid id, IDraftView draft, CancellationToken ct) =>
        await rosters.NamingAsync(new ContactId(id), draft?.Entries ?? [], ct).ConfigureAwait(false) is { Count: > 0 } names
            ? [new DocumentProblem(string.Empty, NotificationErrors.ContactInUse, string.Join(", ", names))]
            : [];
}

internal sealed class RosterObjectType(NotificationConfigStore store, RosterService rosters) : NotificationObjectType(RosterType, store)
{
    public override async Task WriteAsync(NotificationsDbContext db, DraftEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Ref.Id;
        var row = await db.Rosters.AsTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (entry.Operation == EntryOperation.Delete)
        {
            if (row is not null)
            {
                db.Rosters.Remove(row);
            }

            return;
        }

        if (row is null)
        {
            row = new RosterRecord { Id = id };
            db.Rosters.Add(row);
        }

        row.Document = NotificationsJson.Serialize(NotificationsJson.Deserialize<RosterDocument>(entry.Content!.Value)!);
        row.RowVersion++;
    }

    protected override JsonElement Write(JsonElement content) => NotificationsJson.ToElement(NotificationsJson.Deserialize<RosterDocument>(content)!);

    protected override async Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct) =>
        [.. (await Store.GetAsync(ct).ConfigureAwait(false)).Rosters.Values.Select(r =>
            new ConfigDocument(new ConfigObjectRef(RosterType, r.Id.Value), r.Version, NotificationsJson.ToElement(r.Document)))];

    protected override Task<IReadOnlyList<DocumentProblem>> CheckAsync(Guid id, JsonElement content, IDraftView draft, CancellationToken ct) =>
        rosters.ValidateAsync(NotificationsJson.Deserialize<RosterDocument>(content), draft?.Entries ?? [], ct);

    protected override Task<IReadOnlyList<DocumentProblem>> CheckDeleteAsync(Guid id, IDraftView draft, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DocumentProblem>>(rosters.RulesNaming(new RosterId(id), draft?.Entries ?? []) is { Count: > 0 } rules
            ? [new DocumentProblem(string.Empty, NotificationErrors.RosterInUse, string.Join(", ", rules))]
            : []);
}

/// <summary>Applies published <c>notifications.*</c> entries in the publish transaction; the cache reloads after the commit.</summary>
internal sealed class NotificationConfigApplier(IEnumerable<NotificationObjectType> types, IDbContextFactory<NotificationsDbContext> factory, NotificationConfigStore store,
    RosterService rosters, ICalendarUsage? calendars = null) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, IDisposable> _held = new();

    private readonly Dictionary<string, NotificationObjectType> _types = types.ToDictionary(t => t.Type, StringComparer.Ordinal);

    public string Module => NotificationObjectType.ModuleName;

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);

        // Keeps the calendars from going while this publish starts to use them.
        var named = entries.Where(e => e.Operation != EntryOperation.Delete).SelectMany(rosters.ReferencesIn).Select(r => r.Calendar).Distinct(StringComparer.Ordinal).ToList();
        IDisposable? lease = null;
        if (named.Count > 0 && calendars is not null && !calendars.Begin(named, context.Entries).TryGetValue(out lease, out var missing))
        {
            return missing;
        }

        try
        {
            var result = await WriteAsync(entries, connection, transaction, ct).ConfigureAwait(false);
            if (result.IsSuccess && lease is not null)
            {
                _held[context.ChangeSet] = lease;
                lease = null;
            }

            return result;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task<Result<IReadOnlyList<AppliedEntry>>> WriteAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var applied = new List<AppliedEntry>();
        foreach (var entry in entries)
        {
            if (!_types.TryGetValue(entry.Ref.Type, out var type))
            {
                return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type));
            }

            var before = await type.LoadAsync(entry.Ref.Id, ct).ConfigureAwait(false);
            await type.WriteAsync(db, entry, ct).ConfigureAwait(false);
            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, (before?.Version ?? 0) + 1, before?.Content, entry.Content));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return applied;
    }

    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        try
        {
            await store.ReloadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Release(context);
        }
    }

    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        Release(context);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) =>
        await store.ReloadAsync(ct).ConfigureAwait(false);

    private void Release(ConfigApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_held.TryRemove(context.ChangeSet, out var lease))
        {
            lease.Dispose();
        }
    }
}
