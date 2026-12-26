using System.Text;
using System.Threading.Channels;

namespace Watchpoint.Notifications.Internal.Channels.Sms.Modem;

/// <summary>The answer to an AT command.</summary>
/// <param name="Ok">Whether the modem said OK.</param>
/// <param name="Code">The number of <c>+CME ERROR</c> or <c>+CMS ERROR</c>; <see langword="null"/> for a bare ERROR.</param>
/// <param name="Lines">The lines before the result.</param>
internal sealed record AtAnswer(bool Ok, int? Code, IReadOnlyList<string> Lines)
{
    /// <summary>The value of the line that begins with a prefix, e.g. <c>+CSQ:</c>.</summary>
    public string? Value(string prefix) => Lines.LastOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim();
}

/// <summary>The modem does not answer, or no longer: the line is closed and opened again.</summary>
internal sealed class ModemSilentException(string message) : IOException(message);

/// <summary>
/// AT commands over a line (3GPP TS 27.007, 27.005), one at a time: a modem mixes up two. After a <see cref="ModemSilentException"/> nobody knows what it
/// still says, so the session is of no use any more.
/// </summary>
internal sealed class AtCommandSession : IAsyncDisposable
{
    private const string Prompt = ">";
    private const int LongestLine = 4096;

    private readonly ModemLine _line;
    private readonly TimeProvider _time;
    private readonly Channel<string> _said = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleWriter = true });
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Task _reading;

    public AtCommandSession(ModemLine line, TimeProvider time)
    {
        _line = line;
        _time = time;
        _reading = Task.Run(ReadAsync);
    }

    /// <summary>Whether the session can still be used.</summary>
    public bool Usable { get; private set; } = true;

    /// <summary>Sends a command and waits for its result.</summary>
    /// <param name="command">The command, without the end of the line.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The answer.</returns>
    public Task<AtAnswer> SendAsync(string command, TimeSpan timeout, CancellationToken ct) => RunAsync(async limit =>
    {
        await WriteAsync(command + "\r", limit).ConfigureAwait(false);
        return await ResultAsync(command, false, limit).ConfigureAwait(false);
    }, timeout, ct);

    /// <summary>Sends one part of a message: the command, then its body when the modem asks for it.</summary>
    /// <param name="pdu">The part.</param>
    /// <param name="timeout">How long to wait: the network answers, not the modem.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The answer; <c>+CMGS:</c> has the reference of the network.</returns>
    public Task<AtAnswer> SendAsync(SmsPdu pdu, TimeSpan timeout, CancellationToken ct) => RunAsync(async limit =>
    {
        var command = "AT+CMGS=" + pdu.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await WriteAsync(command + "\r", limit).ConfigureAwait(false);
        var answer = await ResultAsync(command, true, limit).ConfigureAwait(false);
        if (!answer.Ok)
        {
            return answer;
        }

        await WriteAsync(pdu.Hex + "\u001A", limit).ConfigureAwait(false);
        return await ResultAsync(pdu.Hex, false, limit).ConfigureAwait(false);
    }, timeout, ct);

    private async Task<AtAnswer> RunAsync(Func<CancellationToken, Task<AtAnswer>> exchange, TimeSpan timeout, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Usable)
            {
                throw new ModemSilentException("closed");
            }

            // What was said unasked, or after the last result.
            while (_said.Reader.TryRead(out _))
            {
            }

            using var clock = new CancellationTokenSource(timeout, _time);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
            Usable = false; // Until the result is there: also when the caller gives up in between.
            try
            {
                var answer = await exchange(limit.Token).ConfigureAwait(false);
                Usable = true;
                return answer;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ModemSilentException("timeout");
            }
            catch (ChannelClosedException)
            {
                throw new ModemSilentException("closed");
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task WriteAsync(string text, CancellationToken ct)
    {
        await _line.Stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
        await _line.Stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<AtAnswer> ResultAsync(string sent, bool prompt, CancellationToken ct)
    {
        List<string> lines = [];
        while (true)
        {
            var line = await _said.Reader.ReadAsync(ct).ConfigureAwait(false);
            if (line == Prompt)
            {
                if (prompt)
                {
                    return new AtAnswer(true, null, lines);
                }
            }
            else if (line == "OK")
            {
                if (!prompt)
                {
                    return new AtAnswer(true, null, lines);
                }
            }
            else if (line is "ERROR" or "NO CARRIER" or "COMMAND NOT SUPPORT")
            {
                return new AtAnswer(false, null, lines);
            }
            else if (line.StartsWith("+CME ERROR:", StringComparison.Ordinal) || line.StartsWith("+CMS ERROR:", StringComparison.Ordinal))
            {
                return new AtAnswer(false, int.TryParse(line.AsSpan(11), System.Globalization.NumberStyles.AllowLeadingWhite, System.Globalization.CultureInfo.InvariantCulture, out var code) ? code : null, lines);
            }
            else if (line != sent)
            {
                lines.Add(line); // Not our own words, which come back until ATE0.
            }
        }
    }

    /// <summary>Reads until the line is closed. The prompt for a body is the only thing that has no end of line.</summary>
    private async Task ReadAsync()
    {
        var buffer = new byte[512];
        var line = new StringBuilder();
        void Say()
        {
            if (line.ToString().Trim() is { Length: > 0 } text)
            {
                _said.Writer.TryWrite(text);
            }

            line.Clear();
        }

        try
        {
            while (await _line.Stream.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var count)
            {
                foreach (var c in Encoding.Latin1.GetString(buffer, 0, count))
                {
                    if (c is '\r' or '\n' || line.Length == LongestLine)
                    {
                        Say();
                    }
                    else
                    {
                        line.Append(c == '\0' ? ' ' : c);
                        if (c == '>' && line.ToString().Trim() == Prompt)
                        {
                            Say();
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Closed by us, unplugged, or gone.
        }
        finally
        {
            _said.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Usable = false;
        try
        {
            _line.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A port that was pulled out.
        }

        // A port that never lets go must not hold up the rest.
        await Task.WhenAny(_reading, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        _one.Dispose();
    }
}
