using System.Text.Json;
using NATS.Client.Core;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;

namespace Watchpoint.Host.Nats;

/// <summary>What the bundled server says about its writing.</summary>
/// <param name="Answered">Whether it answered at all: one that is gone is the business of the supervisor.</param>
/// <param name="WriteError">Its words when a stream cannot write; <see langword="null"/>: all write.</param>
public readonly record struct EventLogWriting(bool Answered, string? WriteError);

/// <summary>The disk of the bundled server and the server on it, for <see cref="EventLogDiskGuard"/> (spec HST §7.5).</summary>
public interface IEventLogDisk
{
    /// <summary>Gets why the disk cannot be measured (a share without a drive letter): no margin is kept then; <see langword="null"/>: it can.</summary>
    Exception? NotMeasured { get; }

    /// <summary>Gets the bytes that are free; <see cref="long.MaxValue"/> when nobody knows.</summary>
    long FreeBytes { get; }

    /// <summary>Gets the size the margin should have; 0: none is kept.</summary>
    long MarginBytes { get; }

    /// <summary>Gets a value indicating whether the margin is there.</summary>
    bool HasMargin { get; }

    /// <summary>Takes away what a start that was cut off left of a margin.</summary>
    void Tidy();

    /// <summary>Makes the margin.</summary>
    /// <exception cref="IOException">There is no room, or the disk does not write; nothing is left of it.</exception>
    void MakeMargin();

    /// <summary>Gives the margin back.</summary>
    void GiveMarginBack();

    /// <summary>Asks the server.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What it says.</returns>
    Task<EventLogWriting> AskAsync(CancellationToken ct);

    /// <summary>Whether this server may restart now: in a cluster one at a time.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether it is its turn.</returns>
    Task<bool> IsTurnAsync(CancellationToken ct);

    /// <summary>Restarts the server in order.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that ends when it runs again.</returns>
    Task RestartAsync(CancellationToken ct);
}

/// <inheritdoc cref="IEventLogDisk"/>
/// <param name="factory">The settings of the server.</param>
/// <param name="settings">The settings of the node.</param>
/// <param name="supervisor">The supervisor of the server.</param>
/// <param name="time">The time.</param>
/// <param name="totalBytes">The size of the disk of a folder; tests replace it.</param>
public sealed class EventLogDisk(NatsProcessSpecFactory factory, NodeSettings settings, ISupervisor supervisor, TimeProvider time, Func<string, long>? totalBytes = null)
    : IEventLogDisk
{
    /// <summary>The name of the margin's file, in the folder of the server but not in its store.</summary>
    internal const string MarginFile = "disk-margin";

    /// <summary>In a cluster every server has its minute, by the order of the names, and begins in the first part of it.</summary>
    private const int SlotSeconds = 60;
    private const int SlotBeginSeconds = 25;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _gather = TimeSpan.FromSeconds(1);

    private string MarginPath => Path.Combine(factory.StorePath, MarginFile);

    private long TotalBytes()
    {
        factory.EnsureStoreDirectory();
        return totalBytes is null ? new DriveInfo(factory.StorePath).TotalSize : totalBytes(factory.StorePath);
    }

    private static (long Bytes, Exception? Error) Measure(Func<long> read)
    {
        try
        {
            return (read(), null);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return (0, ex);
        }
    }

    /// <inheritdoc />
    public Exception? NotMeasured => Measure(TotalBytes).Error;

    /// <inheritdoc />
    public long FreeBytes => Measure(factory.FreeBytes) is { Error: null, Bytes: var free } ? free : long.MaxValue;

    /// <inheritdoc />
    public long MarginBytes => Math.Min(settings.Nats.DiskMarginMb * 1024L * 1024, Measure(TotalBytes).Bytes / 20);

    /// <inheritdoc />
    public bool HasMargin => File.Exists(MarginPath);

    /// <inheritdoc />
    public void Tidy() => File.Delete(MarginPath + ".part");

    /// <inheritdoc />
    public void MakeMargin()
    {
        // Written, not only reserved: some file systems give no room for a hole or for zeros.
        var chunk = new byte[1024 * 1024];
        Random.Shared.NextBytes(chunk);
        var part = MarginPath + ".part";
        try
        {
            using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                for (var left = MarginBytes; left > 0; left -= chunk.Length)
                {
                    BitConverter.TryWriteBytes(chunk, left);
                    file.Write(chunk, 0, (int)Math.Min(left, chunk.Length));
                }

                file.Flush(flushToDisk: true);
            }

            File.Move(part, MarginPath, overwrite: true);
        }
        catch (IOException)
        {
            File.Delete(part);
            throw;
        }
    }

    /// <inheritdoc />
    public void GiveMarginBack() => File.Delete(MarginPath);

    /// <inheritdoc />
    public async Task<EventLogWriting> AskAsync(CancellationToken ct)
    {
        if (Server() is not { State: SupervisedProcessState.Running })
        {
            return default;
        }

        await using var connection = Connection();
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            var answer = await connection.RequestAsync<byte[], byte[]>($"$SYS.REQ.SERVER.{connection.ServerInfo?.Id}.HEALTHZ", "{\"details\":true}"u8.ToArray(),
                replyOpts: new NatsSubOpts { Timeout = _timeout }, cancellationToken: ct).ConfigureAwait(false);
            return answer.Data is { Length: > 0 } data ? Read(data) : default;
        }
        catch (NatsException)
        {
            return default;
        }
    }

    /// <summary>Reads the answer of the server to the question for its health: only what it says about writing counts.</summary>
    internal static EventLogWriting Read(byte[] answer)
    {
        using var json = JsonDocument.Parse(answer);
        if (!json.RootElement.TryGetProperty("data", out var data))
        {
            return default;
        }

        var said = new List<string?>();
        if (data.TryGetProperty("error", out var one) && one.ValueKind == JsonValueKind.String)
        {
            said.Add(one.GetString());
        }

        if (data.TryGetProperty("errors", out var all) && all.ValueKind == JsonValueKind.Array)
        {
            said.AddRange(all.EnumerateArray().Select(e => e.TryGetProperty("error", out var text) ? text.GetString() : null));
        }

        return new EventLogWriting(true, said.FirstOrDefault(s => s is not null && (s.Contains("write error", StringComparison.OrdinalIgnoreCase) || IsSwitchedOff(s))));
    }

    /// <summary>Whether the words of the system mean that there is no room: any other write error is a disk that is broken.</summary>
    internal static bool IsFull(string words) =>
        words.Contains("no space left on device", StringComparison.OrdinalIgnoreCase)
        || words.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase)
        || words.Contains("disk quota exceeded", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the words name only what came of an earlier write that failed. In a cluster the server says nothing else after a full disk
    /// (measured, NATS 2.15.2), and a restart helps: it reads its store again.
    /// </summary>
    internal static bool IsConsequence(string words) => words.Contains("does not match store", StringComparison.OrdinalIgnoreCase) || IsSwitchedOff(words);

    /// <summary>Whether the server switched its store off: it does that when a write fails for want of room, and goes on without (seen in a cluster).
    /// A server that is just starting says the same until its store is read.</summary>
    internal static bool IsSwitchedOff(string words) => words.Contains("JetStream not enabled", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<bool> IsTurnAsync(CancellationToken ct)
    {
        if (settings.Nats.Routes.Count == 0 && !factory.ChecksPeers)
        {
            return true;
        }

        var servers = new SortedSet<string>(factory.ReadPeers().Select(p => p.Server).Append(factory.ServerName), StringComparer.Ordinal);
        await using var connection = Connection();
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            await foreach (var answer in connection.RequestManyAsync<byte[], byte[]>("$SYS.REQ.SERVER.PING.JSZ", [],
                replyOpts: new NatsSubOpts { StartUpTimeout = _timeout, IdleTimeout = _gather }, cancellationToken: ct).ConfigureAwait(false))
            {
                if (answer.Data is { Length: > 0 } data)
                {
                    using var json = JsonDocument.Parse(data);
                    if (json.RootElement.TryGetProperty("server", out var server) && server.TryGetProperty("name", out var name) && name.GetString() is { } text)
                    {
                        servers.Add(text);
                    }
                }
            }
        }
        catch (NatsException)
        {
            // The known ones are enough.
        }

        return IsTurn([.. servers], factory.ServerName, time.GetUtcNow());
    }

    /// <summary>
    /// Whether it is the minute of a server. No lease: that is a record in the log that may not write. The clocks of a cluster differ by less than
    /// the part of the minute in which nobody begins (CLU §6).
    /// </summary>
    internal static bool IsTurn(IReadOnlyList<string> servers, string own, DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        return seconds % SlotSeconds < SlotBeginSeconds && servers[(int)(seconds / SlotSeconds % servers.Count)] == own;
    }

    /// <inheritdoc />
    public Task RestartAsync(CancellationToken ct) => Server()?.RestartAsync(ct) ?? Task.CompletedTask;

    private ISupervisedProcessHandle? Server() => supervisor.Processes.FirstOrDefault(p => p.Name == NatsProcessSpecFactory.ProcessName);

    /// <summary>
    /// A connection for one question: the client library goes on to another member of the cluster when the server it knows is restarted, and this
    /// question is only for the server of this node.
    /// </summary>
    private NatsConnection Connection()
    {
        var endpoint = factory.SystemEndpoint();
        return new NatsConnection(NatsOpts.Default with
        {
            Url = endpoint.Url,
            Name = "watchpoint-disk",
            AuthOpts = NatsClientCheck.AuthOf(endpoint),
            ConnectTimeout = TimeSpan.FromSeconds(2),
        });
    }
}
