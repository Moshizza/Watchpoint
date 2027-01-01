using System.Buffers;
using System.Text.Json;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Transport;

namespace Watchpoint.Integration.Snmp.Polling;

/// <summary>What the connector knows about an agent's reachability.</summary>
internal enum AgentState
{
    /// <summary>Not polled yet.</summary>
    Unknown,

    /// <summary>The last poll succeeded.</summary>
    Online,

    /// <summary>The last poll timed out after retries, or the address did not resolve.</summary>
    Unreachable,

    /// <summary>The agent rejected the credentials (v3 report, or a community the agent ignores is a timeout).</summary>
    AuthenticationFailed,

    /// <summary>A secret of the agent's credential set is not set.</summary>
    ConfigError,
}

/// <summary>The answer to a request to poll an agent.</summary>
internal enum PollTurn
{
    /// <summary>The caller polls now.</summary>
    Started,

    /// <summary>Another poll is running.</summary>
    Busy,

    /// <summary>A poll that started after the request has already completed.</summary>
    Done,
}

/// <summary>The runtime state of one agent: session, poller, mapper, inventory and statistics.</summary>
internal sealed class AgentRuntime(SnmpAgent agent, int position, IReadOnlyList<DeviceProfile> profiles, MibRepository mibs)
{
    /// <summary>Polls a row must be missing from before its device leaves the inventory (debounce).</summary>
    public const int MissingPollsBeforeRemoval = 2;

    private readonly Lock _pollLock = new();
    private TaskCompletionSource? _running;
    private long _started;
    private long _lastCompleted;
    private bool _onTime;
    private bool _skipping;

    public SnmpAgent Agent { get; } = agent;

    public int Position { get; } = position;

    public IReadOnlyList<DeviceProfile> Profiles { get; } = profiles;

    public AgentMapper Mapper { get; } = new(mibs, profiles);

    public AgentSession? Session { get; set; }

    public AgentPoller? Poller { get; set; }

    /// <summary>Gets or sets why the agent cannot be polled (a missing secret), if so.</summary>
    public string? ConfigError { get; set; }

    public AgentState State { get; set; }

    public string? StateDetail { get; set; }

    /// <summary>Gets the agent's devices by native id (profile devices and table rows), in discovery order.</summary>
    public Dictionary<string, AgentDevice> Devices { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the number of consecutive polls each known device was missing from.</summary>
    public Dictionary<string, int> Missing { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> ServerAttributes { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets whether the inventory changed since it was last persisted.</summary>
    public bool Dirty { get; set; }

    public long Polls { get; set; }

    public long Failures { get; set; }

    public DateTimeOffset? LastPollAt { get; set; }

    public TimeSpan LastPollDuration { get; set; }

    public int LastRequests { get; set; }

    public string? LastError { get; set; }

    public IReadOnlyList<string> LastProblems { get; set; } = [];

    /// <summary>Gets the number of the last poll started; a poll with a higher number starts after this was read.</summary>
    public long LastStarted
    {
        get
        {
            lock (_pollLock)
            {
                return _started;
            }
        }
    }

    /// <summary>
    /// Starts a poll unless one is running (one per agent at a time) or a whole poll already ran after number <paramref name="asked"/>.
    /// </summary>
    /// <param name="asked">The value of <see cref="LastStarted"/> when the poll was asked for.</param>
    /// <param name="running">The end of the running poll, for <see cref="PollTurn.Busy"/>.</param>
    public PollTurn Enter(long asked, out Task running)
    {
        lock (_pollLock)
        {
            running = _running?.Task ?? Task.CompletedTask;
            if (_running is not null)
            {
                return PollTurn.Busy;
            }

            if (_lastCompleted > asked)
            {
                return PollTurn.Done;
            }

            _started++;
            _running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return PollTurn.Started;
        }
    }

    /// <summary>A scheduled poll begins. Two in a row without a skip between them end the trouble <see cref="Skipped"/> speaks of.</summary>
    /// <returns>Whether that trouble ends with this one.</returns>
    public bool OnTime()
    {
        lock (_pollLock)
        {
            var over = _skipping && _onTime;
            _skipping = _skipping && !_onTime;
            _onTime = true;
            return over;
        }
    }

    /// <summary>A scheduled poll was skipped.</summary>
    /// <returns>Whether that is news: the first skip since the polls were on time.</returns>
    public bool Skipped()
    {
        lock (_pollLock)
        {
            var news = !_skipping;
            _skipping = true;
            _onTime = false;
            return news;
        }
    }

    /// <summary>Ends the running poll; one that was cancelled does not count for those waiting for a poll.</summary>
    public void Exit(bool completed)
    {
        lock (_pollLock)
        {
            if (completed)
            {
                _lastCompleted = _started;
            }

            _running!.SetResult();
            _running = null;
        }
    }

    /// <summary>
    /// Applies an observation to the inventory: new or changed devices are taken at once, devices missing from
    /// <see cref="MissingPollsBeforeRemoval"/> consecutive polls are dropped. Returns whether the inventory changed.
    /// </summary>
    public bool Apply(AgentObservation observation)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in observation.Devices)
        {
            seen.Add(device.NativeId);
            Missing.Remove(device.NativeId);
            if (!Devices.TryGetValue(device.NativeId, out var known) || !Same(known, device))
            {
                Devices[device.NativeId] = device;
                changed = true;
            }
        }

        foreach (var nativeId in Devices.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            var missing = Missing.GetValueOrDefault(nativeId) + 1;
            if (missing >= MissingPollsBeforeRemoval)
            {
                Devices.Remove(nativeId);
                Missing.Remove(nativeId);
                changed = true;
            }
            else
            {
                Missing[nativeId] = missing;
            }
        }

        if (!SameAttributes(ServerAttributes, observation.ServerAttributes))
        {
            ServerAttributes.Clear();
            foreach (var (name, value) in observation.ServerAttributes)
            {
                ServerAttributes[name] = value;
            }

            changed = true;
        }

        Dirty |= changed;
        return changed;
    }

    /// <summary>Finds the table and row of a device, for commands.</summary>
    public (TableMapping Table, string Index)? RowOf(string nativeId)
    {
        if (!Devices.TryGetValue(nativeId, out var device) || device.TableKey is null || device.Index is null)
        {
            return null;
        }

        foreach (var profile in Profiles)
        {
            foreach (var table in profile.Tables)
            {
                if (profile.Id + "/" + table.Id == device.TableKey)
                {
                    return (table, device.Index);
                }
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ persistence (IConnectionStore)

    /// <summary>The store key of an agent's inventory.</summary>
    public static string StoreKey(string agentId) => "inventory/" + agentId;

    public byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteAttributes(writer, "server", ServerAttributes);
            writer.WriteStartArray("devices");
            foreach (var device in Devices.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("id", device.NativeId);
                writer.WriteString("type", device.Type);
                writer.WriteString("name", device.Name);
                writer.WriteString("table", device.TableKey);
                writer.WriteString("index", device.Index);
                WriteAttributes(writer, "attributes", device.Attributes);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Restores a persisted inventory; an unreadable one is ignored (the next poll rebuilds it).</summary>
    public void Restore(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            foreach (var (name, value) in ReadAttributes(root, "server"))
            {
                ServerAttributes[name] = value;
            }

            foreach (var item in root.GetProperty("devices").EnumerateArray())
            {
                var device = new AgentDevice(item.GetProperty("id").GetString()!, item.GetProperty("type").GetString()!, item.GetProperty("name").GetString()!,
                    ReadAttributes(item, "attributes"), item.GetProperty("table").GetString(), item.GetProperty("index").GetString());
                Devices[device.NativeId] = device;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Devices.Clear();
            ServerAttributes.Clear();
        }
    }

    private static void WriteAttributes(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, string> attributes)
    {
        writer.WriteStartObject(name);
        foreach (var (key, value) in attributes)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    private static Dictionary<string, string> ReadAttributes(JsonElement element, string name)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                attributes[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }

        return attributes;
    }

    private static bool Same(AgentDevice a, AgentDevice b) =>
        a.Type == b.Type && a.Name == b.Name && a.TableKey == b.TableKey && a.Index == b.Index && SameAttributes(a.Attributes, b.Attributes);

    private static bool SameAttributes(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);
}
