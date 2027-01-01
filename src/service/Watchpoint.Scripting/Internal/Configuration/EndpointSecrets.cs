using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>Takes the secrets of HTTP entries from the draft into the vault when they are published (spec CFG §6.3, SCR §9).</summary>
internal sealed class EndpointSecrets(ISecretVault? vault = null)
{
    /// <summary>The module whose secrets are those of drafts (CFG §6.3).</summary>
    private const string Drafts = "Configuration";

    private readonly ConcurrentDictionary<ChangeSetId, List<(SecretId Id, Guid Endpoint)>> _created = new();

    /// <summary>The headers whose secret must be given: none was, or the entry leads somewhere else now.</summary>
    public async Task<IReadOnlyList<Problem>> CheckAsync(EndpointRecord? live, JsonElement content, CancellationToken ct)
    {
        var keeps = HttpEndpoint.Keeps(live, content);
        List<Problem> problems = [];
        foreach (var (_, path, secret) in HttpEndpoint.Secrets(content))
        {
            // Without a reference it is the placeholder of an import, which the configuration reports itself.
            if (secret is { } id && !keeps.Contains(id) && !await IsOfADraftAsync(id, ct).ConfigureAwait(false))
            {
                problems.Add(ScriptReader.Error(ConfigurationErrors.SecretRequired, path));
            }
        }

        return problems;
    }

    /// <summary>The document with the secrets of the vault in place of those of the draft.</summary>
    public async Task<Result<string>> TakeAsync(Guid endpoint, EndpointRecord? live, JsonElement content, ConfigApplyContext context, CancellationToken ct)
    {
        var keeps = HttpEndpoint.Keeps(live, content);
        var document = JsonNode.Parse(content.GetRawText())!.AsObject();
        foreach (var (header, _, secret) in HttpEndpoint.Secrets(content).ToList())
        {
            if (secret is { } kept && keeps.Contains(kept))
            {
                continue;
            }

            if (vault is null || secret is not { } given
                || !(await vault.ReadAsync(given, new SecretOwner(Drafts, context.Draft.Value), "publish of an HTTP entry", ct).ConfigureAwait(false)).TryGetValue(out var read, out _))
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.SecretRequired);
            }

            using (read)
            {
                if (!read.UseAsString(HttpEndpoint.IsSecretValue))
                {
                    return Error.Create(ErrorKind.Validation, ScriptErrors.EndpointSecretUnusable, ("header", header), ("min", HttpEndpoint.MinSecretLength));
                }

                var value = read.Use(v => v.ToArray());
                try
                {
                    var made = await vault.CreateAsync($"script-http/{endpoint:D}/{header}", SecretKind.ApiKey, HttpEndpoint.OwnerOf(endpoint), value, null, ct).ConfigureAwait(false);
                    if (!made.TryGetValue(out var id, out var error))
                    {
                        return error;
                    }

                    _created.GetOrAdd(context.ChangeSet, _ => []).Add((id, endpoint));
                    document["secretHeaders"]![header] = new JsonObject { ["$secretRef"] = id.ToString() };
                }
                finally
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(value);
                }
            }
        }

        return document.ToJsonString();
    }

    /// <summary>The publish did not happen: what was taken into the vault for it goes.</summary>
    public async Task AbortAsync(ChangeSetId changeSet, CancellationToken ct)
    {
        if (_created.TryRemove(changeSet, out var created) && vault is not null)
        {
            foreach (var (id, endpoint) in created)
            {
                await vault.DeleteAsync(id, HttpEndpoint.OwnerOf(endpoint), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The publish happened: what an entry had before and does not use any more goes.</summary>
    public async Task CompleteAsync(ChangeSetId changeSet, IEnumerable<AppliedEntry> applied, CancellationToken ct)
    {
        _created.TryRemove(changeSet, out _);
        foreach (var entry in vault is null ? [] : applied.Where(a => a.Ref.Type == HttpEndpoint.Type))
        {
            var used = entry.After is { } after ? HttpEndpoint.Secrets(after).Select(s => s.Secret).OfType<SecretId>().ToHashSet() : [];
            foreach (var old in (await vault!.ListAsync(HttpEndpoint.OwnerOf(entry.Ref.Id), ct).ConfigureAwait(false)).Where(s => !used.Contains(s.Id)))
            {
                await vault.DeleteAsync(old.Id, old.Owner, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> IsOfADraftAsync(SecretId id, CancellationToken ct) =>
        vault is not null && (await vault.GetMetadataAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var metadata, out _) && metadata.Owner.Module == Drafts;
}
