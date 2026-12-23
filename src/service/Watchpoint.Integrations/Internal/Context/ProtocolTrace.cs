using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Loading;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>
/// The protocol trace of a connection (spec IRT §8): whether it is on, and what the connector logged while it was, for the
/// download. The buffer holds masked text only, in memory, bounded in entries and bytes (the oldest go first). It is cleared
/// when a new trace starts after the last one ended, <see cref="Retention"/> after the end, and with the connection.
/// </summary>
internal sealed class ProtocolTrace(TimeProvider time)
{
    public const int MaxEntries = 5_000;
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The longest text kept of one entry, in characters.</summary>
    public const int MaxEntryLength = 16 * 1024;

    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private const string Truncated = "… (truncated)";

    private readonly Lock _lock = new();
    private readonly Queue<string> _lines = new();
    private long _untilTicks;
    private int _bytes;
    private long _dropped;

    public DateTimeOffset? Until => Interlocked.Read(ref _untilTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    public bool IsOn => Interlocked.Read(ref _untilTicks) > time.GetUtcNow().UtcTicks;

    /// <summary>Gets the size of the buffer (tests).</summary>
    public (int Entries, int Bytes) Size
    {
        get
        {
            lock (_lock)
            {
                return (_lines.Count, _bytes);
            }
        }
    }

    /// <summary>Starts, prolongs or stops the trace. A trace that was not running starts with an empty buffer; stopping keeps it.</summary>
    /// <param name="until">Until when the trace is on; <see langword="null"/> stops it now.</param>
    public void Set(DateTimeOffset? until)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (until == Until)
            {
                return;
            }

            if (until > now)
            {
                if (!IsOn)
                {
                    Clear();
                }

                Interlocked.Exchange(ref _untilTicks, until.Value.UtcTicks);
            }
            else if (IsOn)
            {
                // Stopped by hand: the retention counts from now.
                Interlocked.Exchange(ref _untilTicks, now.UtcTicks);
            }
        }
    }

    /// <summary>Adds what the connector logged, if the trace is on.</summary>
    /// <param name="level">The level.</param>
    /// <param name="eventId">The event.</param>
    /// <param name="masked">The text, already masked as in the node's log.</param>
    /// <param name="redaction">Masks what only a file that leaves the node must not hold (<see cref="SecretRedaction.MaskShort"/>).</param>
    public void Add(LogLevel level, EventId eventId, string masked, SecretRedaction redaction)
    {
        if (!IsOn)
        {
            return;
        }

        // Masked before it is cut: a cut secret would not be recognised.
        var text = redaction.MaskShort(masked);
        if (text.Length > MaxEntryLength)
        {
            text = string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[MaxEntryLength - 1]) ? MaxEntryLength - 1 : MaxEntryLength), Truncated);
        }

        // One entry per line start: the lines after the first are indented, so no payload can pass for an entry.
        text = text.ReplaceLineEndings("\n    ");
        var name = string.IsNullOrEmpty(eventId.Name) ? eventId.Id.ToString(CultureInfo.InvariantCulture) : eventId.Name;
        var line = $"{time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)} {level} {name}: {text}\n";
        var size = Encoding.UTF8.GetByteCount(line);
        lock (_lock)
        {
            if (!IsOn)
            {
                return;
            }

            _lines.Enqueue(line);
            _bytes += size;
            while (_lines.Count > MaxEntries || _bytes > MaxBytes)
            {
                _bytes -= Encoding.UTF8.GetByteCount(_lines.Dequeue());
                _dropped++;
            }
        }
    }

    /// <summary>Clears the buffer once the trace ended <see cref="Retention"/> ago (the watchdog and every read).</summary>
    public void Expire()
    {
        lock (_lock)
        {
            if (_lines.Count > 0 && Until + Retention <= time.GetUtcNow())
            {
                Clear();
            }
        }
    }

    /// <summary>The trace as text: a header, then the entries, oldest first.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The text.</returns>
    public string Render(Guid connection)
    {
        Expire();
        lock (_lock)
        {
            var text = new StringBuilder(_bytes + 256)
                .Append(CultureInfo.InvariantCulture, $"# Watchpoint protocol trace of connection {connection:D}\n")
                .Append(CultureInfo.InvariantCulture, $"# {_lines.Count} entries, {_dropped} older entries dropped\n");
            foreach (var line in _lines)
            {
                text.Append(line);
            }

            return text.ToString();
        }
    }

    private void Clear()
    {
        _lines.Clear();
        _bytes = 0;
        _dropped = 0;
    }
}
