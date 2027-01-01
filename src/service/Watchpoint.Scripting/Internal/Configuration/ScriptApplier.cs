using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>Writes the published scripts in the publish transaction (spec CFG §7.1); after the commit the node that runs them deploys them (SCR §6).</summary>
internal sealed class ScriptApplier(IScriptStore store, ScriptRunner runner, TimeProvider time) : IConfigApplier
{
    /// <inheritdoc />
    public string Module => ScriptDocuments.ModuleName;

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var live = (await store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        List<ScriptRecord> written = [];
        List<(Guid Id, long Version)> replaced = [];
        List<AppliedEntry> applied = [];
        foreach (var entry in entries)
        {
            var before = live.GetValueOrDefault(entry.Ref.Id);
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
                replaced.Add((before.Id, before.Version));
            }

            var version = 0L;
            if (entry.Operation != EntryOperation.Delete)
            {
                version = (before?.Version ?? 0) + 1;
                written.Add(new ScriptRecord
                {
                    Id = entry.Ref.Id,
                    Key = ScriptReader.KeyOf(entry.Content)!,
                    Document = entry.Content!.Value.GetRawText(),
                    Version = version,
                    PublishedAt = time.GetUtcNow(),
                });
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, version, before is null ? null : ScriptDocuments.Of(before).Content,
                entry.Operation == EntryOperation.Delete ? null : entry.Content));
        }

        var gone = replaced.Select(r => r.Id).ToHashSet();
        var keys = live.Values.Where(r => !gone.Contains(r.Id)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        if (written.FirstOrDefault(r => !keys.Add(r.Key)) is { } twice)
        {
            return Error.Create(ErrorKind.Validation, ScriptErrors.KeyDuplicate, ("key", twice.Key));
        }

        await store.WriteAsync(new ScriptWrite(written, replaced), connection, transaction, ct).ConfigureAwait(false);
        return applied;
    }

    /// <inheritdoc />
    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        runner.Changed();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        runner.Changed();
        return ValueTask.CompletedTask;
    }
}
