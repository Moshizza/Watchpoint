using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Hooks;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>
/// Writes the published scripts and HTTP entries in the publish transaction (spec CFG §7.1); after the commit the node that runs the scripts deploys
/// them (SCR §6).
/// </summary>
internal sealed class ScriptApplier(IScriptStore store, ScriptRunner runner, EndpointSecrets secrets, ScriptEventTypes events, TimeProvider time, HookSecrets? hooks = null) : IConfigApplier
{
    /// <inheritdoc />
    public string Module => ScriptDocuments.ModuleName;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var done = false;
        try
        {
            var result = await ApplyAsync(entries, connection, transaction, context, ct).ConfigureAwait(false);
            done = result.IsSuccess;
            return result;
        }
        finally
        {
            // Only a prepare that returned is aborted by CFG.
            if (!done)
            {
                await secrets.AbortAsync(context.ChangeSet, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(applied);
        ArgumentNullException.ThrowIfNull(context);
        runner.Changed();

        // First: nothing makes up for the secrets later. The events are read again by the reload that follows a failure.
        await secrets.CompleteAsync(context.ChangeSet, applied, ct).ConfigureAwait(false);
        foreach (var script in hooks is null ? [] : applied.Where(a => a.Ref.Type == ScriptDocuments.Type && a.Operation == EntryOperation.Delete))
        {
            await hooks!.KeepOnlyAsync(script.Ref.Id, [], ct).ConfigureAwait(false);
        }

        await events.ApplyAsync(applied).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        await secrets.AbortAsync(context.ChangeSet, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        runner.Changed();
        await events.LoadAsync(ct).ConfigureAwait(false);
    }

    private async Task<Result<IReadOnlyList<AppliedEntry>>> ApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        var scripts = await store.ListAsync(ct).ConfigureAwait(false);
        var live = scripts.Concat<PublishedRecord>(await store.ListEndpointsAsync(ct).ConfigureAwait(false)).ToDictionary(r => ScriptDocuments.Of(r).Ref);
        List<PublishedRecord> written = [];
        List<PublishedRecord> replaced = [];
        List<AppliedEntry> applied = [];
        foreach (var entry in entries)
        {
            var before = live.GetValueOrDefault(entry.Ref);
            var reason = entry.Operation switch
            {
                EntryOperation.Create when before is not null => "id_taken",
                EntryOperation.Update or EntryOperation.Delete when before is null => "not_found",
                EntryOperation.Create or EntryOperation.Update when ScriptReader.KeyOf(entry.Content) is null => "content_required",
                _ => null,
            };
            if (reason is not null)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
            }

            if (before is not null)
            {
                replaced.Add(before);
            }

            PublishedRecord? after = null;
            if (entry.Operation != EntryOperation.Delete)
            {
                var content = entry.Content!.Value;
                after = entry.Ref.Type == HttpEndpoint.Type ? new EndpointRecord() : new ScriptRecord { PublishedAt = time.GetUtcNow() };
                after.Id = entry.Ref.Id;
                after.Key = ScriptReader.KeyOf(content)!;
                after.Version = (before?.Version ?? 0) + 1;
                after.Document = content.GetRawText();
                if (after is EndpointRecord)
                {
                    if (!(await secrets.TakeAsync(entry.Ref.Id, before as EndpointRecord, content, context, ct).ConfigureAwait(false)).TryGetValue(out var document, out var refused))
                    {
                        return refused;
                    }

                    after.Document = document;
                }

                written.Add(after);
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, after?.Version ?? 0, before is null ? null : ScriptDocuments.Of(before).Content, after is null ? null : ScriptDocuments.Of(after).Content));
        }

        var keys = live.Values.Except(replaced).Select(KeyOf).ToHashSet();
        if (written.FirstOrDefault(r => !keys.Add(KeyOf(r))) is { } twice)
        {
            return Error.Create(ErrorKind.Validation, ScriptErrors.KeyDuplicate, ("key", twice.Key));
        }

        await store.WriteAsync(new ScriptWrite(written, replaced), connection, transaction, ct).ConfigureAwait(false);
        return applied;
    }

    /// <summary>A script and an HTTP entry may have the same key.</summary>
    private static (Type, string) KeyOf(PublishedRecord record) => (record.GetType(), record.Key);
}
