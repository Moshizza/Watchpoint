using Watchpoint.Integration.Snmp.Profiles;

namespace Watchpoint.Integration.Snmp.Polling;

/// <summary>A table to walk: its profile key and the columns it needs.</summary>
internal sealed record TablePlan(string Key, DeviceProfile Profile, TableMapping Table, IReadOnlyList<string> Columns);

/// <summary>What one poll cycle of an agent requests.</summary>
/// <param name="Scalars">Every scalar instance OID, in first-use order.</param>
/// <param name="GetBatches">The scalars in GET requests of at most <c>maxVarbinds</c>.</param>
/// <param name="Tables">The tables to walk.</param>
internal sealed record AgentPlan(IReadOnlyList<string> Scalars, IReadOnlyList<IReadOnlyList<string>> GetBatches, IReadOnlyList<TablePlan> Tables);

/// <summary>Plans GET batches and table walks for an agent's profiles (C-SNMP §6.2).</summary>
internal static class PollPlanner
{
    /// <summary><c>SNMPv2-MIB::sysUpTime.0</c>, always polled: it detects agent restarts (counter discontinuity).</summary>
    public const string SysUpTime = "1.3.6.1.2.1.1.3.0";

    public static AgentPlan Plan(SnmpAgent agent, IReadOnlyList<DeviceProfile> profiles, Func<string, bool>? skip = null)
    {
        var scalars = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string oid)
        {
            if (oid != ProfileTemplate.IndexReference && (skip is null || !skip(oid)) && seen.Add(oid))
            {
                scalars.Add(oid);
            }
        }

        Add(SysUpTime);
        var tables = new List<TablePlan>();
        foreach (var profile in profiles)
        {
            foreach (var scalar in profile.Scalars)
            {
                Add(scalar.Value.Oid);
            }

            foreach (var device in profile.Devices)
            {
                foreach (var reference in device.Name.References)
                {
                    Add(reference);
                }
            }

            foreach (var table in profile.Tables)
            {
                var columns = table.WalkColumns.Where(c => skip is null || !skip(c)).ToList();
                if (columns.Count > 0)
                {
                    tables.Add(new TablePlan(profile.Id + "/" + table.Id, profile, table, columns));
                }
            }
        }

        return new AgentPlan(scalars, [.. scalars.Chunk(agent.MaxVarbinds).Select(c => (IReadOnlyList<string>)c)], tables);
    }
}
