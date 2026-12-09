using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Snmp.Polling;

/// <summary>A device of an agent: declared by a profile or one table row.</summary>
/// <param name="NativeId">The device native id (unique within the agent).</param>
/// <param name="Type">The device type.</param>
/// <param name="Name">The display name.</param>
/// <param name="Attributes">The attributes read from the agent.</param>
/// <param name="TableKey">The table the row comes from, if any.</param>
/// <param name="Index">The row index suffix, if any.</param>
internal sealed record AgentDevice(string NativeId, string Type, string Name, IReadOnlyDictionary<string, string> Attributes, string? TableKey, string? Index);

/// <summary>One property value to report; <see cref="Device"/> is null for the agent's implicit device (<c>agent</c>).</summary>
internal sealed record PropertyUpdate(string? Device, string Path, WpValue Value);

/// <summary>What a poll cycle means: the agent's attributes, its devices and their property values.</summary>
internal sealed record AgentObservation(
    IReadOnlyDictionary<string, string> ServerAttributes,
    IReadOnlyList<AgentDevice> Devices,
    IReadOnlyList<PropertyUpdate> Properties,
    IReadOnlyList<string> Problems,
    bool Restarted);

/// <summary>Maps poll results to devices and values through the agent's profiles (C-SNMP §4, §6.2).</summary>
internal sealed class AgentMapper(MibRepository mibs, IReadOnlyList<DeviceProfile> profiles)
{
    private readonly Dictionary<string, (string Profile, TableMapping Table)> _tables = profiles
        .SelectMany(p => p.Tables.Select(t => (Key: p.Id + "/" + t.Id, p.Id, t)))
        .ToDictionary(x => x.Key, x => (x.Id, x.t), StringComparer.Ordinal);

    private decimal? _lastUpTime;

    public RateTracker Rates { get; } = new();

    public AgentObservation Map(PollResult result, DateTimeOffset now)
    {
        var problems = new List<string>();
        var restarted = false;
        if (result.Scalars.TryGetValue(PollPlanner.SysUpTime, out var upTime) && upTime.Number is { } ticks)
        {
            // sysUpTime went back: the agent restarted, counters are discontinuous.
            if (_lastUpTime is { } last && ticks < last)
            {
                Rates.Reset();
                restarted = true;
            }

            _lastUpTime = ticks;
        }

        var serverAttributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var devices = new List<AgentDevice>();
        var properties = new List<PropertyUpdate>();
        var ids = new HashSet<string>(StringComparer.Ordinal) { ProfileLoader.AgentDeviceId };
        foreach (var profile in profiles)
        {
            foreach (var declared in profile.Devices)
            {
                if (!ids.Add(declared.NativeId))
                {
                    continue;
                }

                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var scalar in profile.Scalars.Where(s => s.Device == declared.NativeId && s.Value.Attribute is not null))
                {
                    if (result.Scalars.TryGetValue(scalar.Value.Oid, out var value) && ValueMapper.ToAttribute(scalar.Value, value) is { } text)
                    {
                        attributes[scalar.Value.Attribute!] = text;
                    }
                }

                var name = declared.Name.Render(oid => result.Scalars.TryGetValue(oid, out var v) ? Display(oid, v) : null);
                devices.Add(new AgentDevice(declared.NativeId, declared.Type, string.IsNullOrWhiteSpace(name) ? declared.NativeId : name, attributes, null, null));
            }

            foreach (var scalar in profile.Scalars)
            {
                if (!result.Scalars.TryGetValue(scalar.Value.Oid, out var value) || scalar.Value.Mode == ValueMode.ContactOnly)
                {
                    continue;
                }

                if (scalar.Device is null && scalar.Value.Attribute is { } attribute && ValueMapper.ToAttribute(scalar.Value, value) is { } text)
                {
                    serverAttributes[attribute] = text;
                }

                if (scalar.Value.Property is { } path)
                {
                    Report(scalar.Device, path, scalar.Value, value, null);
                }
            }
        }

        foreach (var (key, walked) in result.Tables)
        {
            if (!_tables.TryGetValue(key, out var entry))
            {
                continue;
            }

            var table = entry.Table;
            var indices = new SortedSet<string>(walked.Values.SelectMany(c => c.Keys), MibRepository.OidComparer.Instance);
            foreach (var index in indices)
            {
                SnmpValue? Cell(string oid) => walked.TryGetValue(oid, out var column) && column.TryGetValue(index, out var v) ? v : null;
                if (table.Include is { } include && !include.Evaluate(oid => Cell(oid) is { } v ? (v.Text, Label(oid, v)) : (null, null)))
                {
                    continue;
                }

                var nativeId = table.NativeId.Render(oid => oid == ProfileTemplate.IndexReference ? index : Cell(oid)?.Text);
                if (string.IsNullOrWhiteSpace(nativeId) || nativeId.Length > 256)
                {
                    problems.Add($"Table {key} row {index}: no native id from {table.NativeId}");
                    continue;
                }

                if (!ids.Add(nativeId))
                {
                    problems.Add($"Table {key} row {index}: native id {nativeId} is already used");
                    continue;
                }

                var name = table.Name.Render(oid => oid == ProfileTemplate.IndexReference ? index : Cell(oid) is { } v ? Display(oid, v) : null);
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var column in table.Columns)
                {
                    if (Cell(column.Oid) is not { } value)
                    {
                        continue;
                    }

                    if (column.Attribute is { } attribute && ValueMapper.ToAttribute(column, value) is { } text)
                    {
                        attributes[attribute] = text;
                    }

                    if (column.Property is { } path)
                    {
                        Report(nativeId, path, column, value, column.PercentOf is { } other ? Cell(other) : null);
                    }
                }

                devices.Add(new AgentDevice(nativeId, table.Type, string.IsNullOrWhiteSpace(name) ? nativeId : name, attributes, key, index));
            }
        }

        return new AgentObservation(serverAttributes, devices, properties, problems, restarted);

        void Report(string? device, string path, ValueMapping mapping, SnmpValue value, SnmpValue? percentOf)
        {
            if (!SnmpCatalog.Default.Properties.TryGetValue(path, out var target))
            {
                return;
            }

            var mapped = ValueMapper.ToProperty(mapping, target, value, percentOf, Rates, (device ?? string.Empty) + "|" + path, now, out var problem);
            if (mapped is { } v)
            {
                properties.Add(new PropertyUpdate(device, path, v));
            }
            else if (problem is not null)
            {
                problems.Add(problem);
            }
        }
    }

    /// <summary>Gets the MIB enumeration label of a value of a column or scalar OID.</summary>
    private string? Label(string oid, SnmpValue value) =>
        value.Number is { } n && mibs.Lookup(oid, out _) is { } node && mibs.TypeOf(node)?.Enums is { } enums && enums.TryGetValue((long)n, out var label)
            ? label
            : null;

    private string Display(string oid, SnmpValue value) => Label(oid, value) ?? value.Text;
}
