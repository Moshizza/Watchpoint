using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal.Groups;

/// <summary>A group known by the client key of its request.</summary>
/// <param name="Group">The group.</param>
/// <param name="Content">What was requested (<see cref="GroupClientKeys.ContentOf"/>).</param>
/// <param name="Count">The number of targets.</param>
/// <param name="At">When it was requested.</param>
internal sealed record GroupKeyEntry(CommandId Group, string Content, int Count, DateTimeOffset At);

/// <summary>
/// The client keys of the group requests (spec CMD §10). The truth is <c>WP_SYS</c>: <c>commandGroup.requested</c> carries the
/// key, so a request sent again after a restart, or to another node after a failover, finds its group. The first record of a
/// key counts, for <see cref="CommandsOptions.IdempotencyWindow"/>. The records are read when a request needs them, up to the
/// end of the stream at that moment.
/// </summary>
internal sealed class GroupClientKeys(ICommandSysRecords sys, ILogRecordTypeRegistry registry, CommandsOptions options, TimeProvider time) : IDisposable
{
    private readonly ConcurrentDictionary<(UserId Identity, string Key), GroupKeyEntry> _entries = new();
    private readonly Dictionary<(UserId Identity, string Key), TaskCompletionSource> _busy = [];
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private long _position;

    /// <summary>The group that holds a key now, as far as the records were read.</summary>
    public GroupKeyEntry? Find(UserId identity, string key) =>
        _entries.TryGetValue((identity, key), out var entry) && entry.At + options.IdempotencyWindow > time.GetUtcNow() ? entry : null;

    /// <summary>Reads the group records written until now, by any node.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that ends when they are read.</returns>
    /// <exception cref="PipelineException">The log does not answer.</exception>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        await _reading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await foreach (var batch in sys.ReadRequestedAsync(_position == 0 ? 0 : _position + 1, ct).ConfigureAwait(false))
            {
                foreach (var record in batch.Records.Where(registry.CanRead))
                {
                    Apply(record.BodyAs<CommandGroupRequestedBody>(registry), record.Envelope.Ts);
                }

                _position = Math.Max(_position, batch.Position);
            }

            var now = time.GetUtcNow();
            foreach (var entry in _entries.Where(e => e.Value.At + options.IdempotencyWindow <= now))
            {
                _entries.TryRemove(entry);
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    /// <summary>Requests with the same key are handled one after the other on this node.</summary>
    /// <param name="identity">Who requests.</param>
    /// <param name="key">The key.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>To dispose when the request is handled.</returns>
    public async Task<IDisposable> EnterAsync(UserId identity, string key, CancellationToken ct)
    {
        while (true)
        {
            Task other;
            lock (_gate)
            {
                if (!_busy.TryGetValue((identity, key), out var holder))
                {
                    _busy[(identity, key)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new Turn(this, (identity, key));
                }

                other = holder.Task;
            }

            await other.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A hash of what a group request asks for: target, command, arguments, reason, priority and times. Not the step-up proof,
    /// which is new each time. A selector counts as it was given: the devices it selects may change.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns>The hash, in hexadecimal.</returns>
    public static string ContentOf(CommandRequest request)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            json.WriteStringValue(request.Path.Value);
            if (request.Arguments.ValueKind == JsonValueKind.Undefined)
            {
                json.WriteNullValue();
            }
            else
            {
                request.Arguments.WriteTo(json);
            }

            json.WriteStringValue(request.Reason);
            json.WriteStringValue(request.Priority?.ToString());
            json.WriteStringValue(request.NotBefore?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            json.WriteStringValue(request.Timeout?.ToString("c", CultureInfo.InvariantCulture));
            WriteTarget(json, request.Target);
            json.WriteEndArray();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    public void Dispose() => _reading.Dispose();

    private void Apply(CommandGroupRequestedBody body, DateTimeOffset at)
    {
        if (body is not { ClientKey: { } key, Content: { } content })
        {
            return;
        }

        var entry = new GroupKeyEntry(body.GroupId, content, body.Count, at);
        _entries.AddOrUpdate((body.Issuer.Identity, key), entry, (_, first) => first.At + options.IdempotencyWindow > at ? first : entry);
    }

    private static void WriteTarget(Utf8JsonWriter json, CommandTargetSpec target)
    {
        switch (target)
        {
            case CommandTargetSpec.Device one:
                WriteSet(json, [one.Id]);
                break;
            case CommandTargetSpec.Devices many:
                WriteSet(json, many.Ids);
                break;
            case CommandTargetSpec.Selector { Query: var q }:
                json.WriteStartObject();
                Named("servers", q.Servers);
                Named("locations", q.LocationsSubtree);
                Named("types", q.Types);
                Named("categories", q.Categories);
                Named("capabilities", q.Capabilities);
                Named("tagsAll", q.TagsAll);
                Named("tagsAny", q.TagsAny);
                Named("within", q.Within);
                json.WriteString("text", q.Text);
                json.WriteString("enabled", q.Enabled?.ToString());
                json.WriteString("maintenance", q.Maintenance?.ToString());
                json.WriteString("orphaned", q.Orphaned?.ToString());
                json.WriteString("parent", q.Parent?.ToString());
                json.WriteBoolean("rootsOnly", q.RootsOnly);
                json.WriteEndObject(); // the sort order selects nothing
                break;
            default:
                throw new ArgumentException("Unknown target.", nameof(target));
        }

        void Named<T>(string name, IEnumerable<T>? items)
        {
            json.WritePropertyName(name);
            WriteSet(json, items);
        }
    }

    private static void WriteSet<T>(Utf8JsonWriter json, IEnumerable<T>? items)
    {
        if (items is null)
        {
            json.WriteNullValue();
            return;
        }

        json.WriteStartArray();
        foreach (var item in items.Select(i => i?.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            json.WriteStringValue(item);
        }

        json.WriteEndArray();
    }

    private void Leave((UserId, string) key)
    {
        TaskCompletionSource? turn;
        lock (_gate)
        {
            _busy.Remove(key, out turn);
        }

        turn?.TrySetResult();
    }

    private sealed class Turn(GroupClientKeys owner, (UserId, string) key) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                owner.Leave(key);
            }
        }
    }
}
