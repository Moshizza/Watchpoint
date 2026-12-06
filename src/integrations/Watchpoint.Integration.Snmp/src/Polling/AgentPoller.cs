using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Transport;

namespace Watchpoint.Integration.Snmp.Polling;

/// <summary>The values of one poll cycle.</summary>
internal sealed class PollResult
{
    /// <summary>Gets the scalar values by instance OID.</summary>
    public Dictionary<string, SnmpValue> Scalars { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the walked tables: table key → column OID → index suffix → value.</summary>
    public Dictionary<string, Dictionary<string, SortedDictionary<string, SnmpValue>>> Tables { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the OIDs found unsupported during this cycle.</summary>
    public List<string> Unsupported { get; } = [];

    public int Requests { get; set; }
}

/// <summary>Walks table columns with GETBULK (v2c/v3) or GETNEXT (v1), limited to the requested columns.</summary>
internal static class TableWalker
{
    /// <summary>The most rows read per column, a guard against agents that never end a table.</summary>
    public const int MaxRows = 10_000;

    public static async ValueTask<Dictionary<string, SortedDictionary<string, SnmpValue>>> WalkAsync(
        ISnmpClient client,
        AgentSession session,
        IReadOnlyList<string> columns,
        Action? onRequest,
        CancellationToken ct)
    {
        var result = columns.ToDictionary(c => c, _ => new SortedDictionary<string, SnmpValue>(MibRepository.OidComparer.Instance), StringComparer.Ordinal);
        var cursors = columns.ToDictionary(c => c, c => c, StringComparer.Ordinal);
        var active = columns.Distinct(StringComparer.Ordinal).ToList();
        var agent = session.Agent;
        while (active.Count > 0)
        {
            var chunk = active.Take(agent.MaxVarbinds).ToList();
            var oids = chunk.Select(c => cursors[c]).ToList();
            var bulk = agent.Version != SnmpVersionCode.V1;
            var repetitions = bulk ? Math.Max(1, Math.Min(agent.MaxRepetitions, agent.MaxVarbinds / chunk.Count)) : 1;
            onRequest?.Invoke();
            var response = await client.SendAsync(session, bulk ? SnmpRequest.GetBulk(oids, repetitions) : SnmpRequest.GetNext(oids), ct)
                .ConfigureAwait(false);
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (response.ErrorStatus != SnmpErrorStatus.NoError)
            {
                // v1 noSuchName on GETNEXT: that column reached the end of the MIB view; any other error ends the walk of the chunk.
                if (response.ErrorStatus == SnmpErrorStatus.NoSuchName && response.ErrorIndex > 0 && response.ErrorIndex <= chunk.Count)
                {
                    done.Add(chunk[response.ErrorIndex - 1]);
                }
                else
                {
                    done.UnionWith(chunk);
                }
            }
            else
            {
                for (var k = 0; k < response.Varbinds.Count; k++)
                {
                    var column = chunk[k % chunk.Count];
                    if (done.Contains(column))
                    {
                        continue;
                    }

                    var varbind = response.Varbinds[k];
                    var prefix = column + ".";
                    if (varbind.Value.Type == SnmpValueType.EndOfMibView || !varbind.Oid.StartsWith(prefix, StringComparison.Ordinal)
                        || MibRepository.OidComparer.Instance.Compare(varbind.Oid, cursors[column]) <= 0)
                    {
                        done.Add(column);
                        continue;
                    }

                    result[column][varbind.Oid[prefix.Length..]] = varbind.Value;
                    cursors[column] = varbind.Oid;
                    if (result[column].Count >= MaxRows)
                    {
                        done.Add(column);
                    }
                }

                if (response.Varbinds.Count == 0)
                {
                    done.UnionWith(chunk);
                }
            }

            active.RemoveAll(done.Contains);
        }

        return result;
    }
}

/// <summary>
/// Polls one agent: GET batches of scalars and table walks per plan. Unsupported OIDs (noSuchObject, noSuchInstance, v1 noSuchName)
/// are skipped and retried every 30 minutes (C-SNMP §6.2). Request failures propagate as <see cref="SnmpRequestException"/>.
/// </summary>
internal sealed class AgentPoller(ISnmpClient client, AgentSession session, IReadOnlyList<DeviceProfile> profiles, TimeProvider time)
{
    public static readonly TimeSpan UnsupportedRetry = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, DateTimeOffset> _unsupported = new(StringComparer.Ordinal);

    public AgentSession Session => session;

    public IReadOnlyList<DeviceProfile> Profiles => profiles;

    /// <summary>Gets the OIDs currently skipped as unsupported, with the time they are retried.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> Unsupported => _unsupported;

    public async ValueTask<PollResult> PollAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var due in _unsupported.Where(u => u.Value <= now).Select(u => u.Key).ToList())
        {
            _unsupported.Remove(due);
        }

        var plan = PollPlanner.Plan(session.Agent, profiles, _unsupported.ContainsKey);
        var result = new PollResult();
        foreach (var batch in plan.GetBatches)
        {
            await GetAsync([.. batch], result, ct).ConfigureAwait(false);
        }

        foreach (var table in plan.Tables)
        {
            var walked = await TableWalker.WalkAsync(client, session, table.Columns, () => result.Requests++, ct).ConfigureAwait(false);
            result.Tables[table.Key] = walked;
        }

        return result;
    }

    private async ValueTask GetAsync(List<string> oids, PollResult result, CancellationToken ct)
    {
        while (oids.Count > 0)
        {
            result.Requests++;
            var response = await client.SendAsync(session, SnmpRequest.Get(oids), ct).ConfigureAwait(false);
            if (response.ErrorStatus == SnmpErrorStatus.NoSuchName && response.ErrorIndex > 0 && response.ErrorIndex <= oids.Count)
            {
                // SNMPv1: one unknown OID fails the whole request; drop it and ask again for the others.
                MarkUnsupported(oids[response.ErrorIndex - 1], result);
                oids.RemoveAt(response.ErrorIndex - 1);
                continue;
            }

            if (response.ErrorStatus != SnmpErrorStatus.NoError)
            {
                return;
            }

            foreach (var varbind in response.Varbinds)
            {
                if (varbind.Value.Type is SnmpValueType.NoSuchObject or SnmpValueType.NoSuchInstance or SnmpValueType.EndOfMibView)
                {
                    MarkUnsupported(varbind.Oid, result);
                }
                else
                {
                    result.Scalars[varbind.Oid] = varbind.Value;
                }
            }

            return;
        }
    }

    private void MarkUnsupported(string oid, PollResult result)
    {
        _unsupported[oid] = time.GetUtcNow() + UnsupportedRetry;
        result.Unsupported.Add(oid);
    }
}
