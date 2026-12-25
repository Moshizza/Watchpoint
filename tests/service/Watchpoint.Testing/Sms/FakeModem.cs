using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Watchpoint.Testing.Sms;

/// <summary>An SMS that the modem took.</summary>
/// <param name="To">The number.</param>
/// <param name="Text">The text of this part.</param>
/// <param name="Reference">What the parts of one message have in common; <see langword="null"/> for a message of one part.</param>
/// <param name="Part">The number of the part, from 1.</param>
/// <param name="Parts">How many there are.</param>
public sealed record TakenSms(string To, string Text, byte? Reference, int Part, int Parts);

/// <summary>
/// A stand-in for a GSM modem: answers AT commands as 3GPP TS 27.005 and 27.007 say, over TCP or any other stream, and reads the PDUs by itself.
/// It is written from the standard; no real modem was at hand.
/// </summary>
public sealed class FakeModem : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly TaskCompletionSource _unanswered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _accepting;
    private int _connected;

    /// <summary>Initializes a new instance of the <see cref="FakeModem"/> class, which listens on a port of its own.</summary>
    public FakeModem()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptAsync();
    }

    /// <summary>Gets the TCP port.</summary>
    public int Port { get; }

    /// <summary>Gets or sets the PIN of the SIM; <see langword="null"/> when it asks for none.</summary>
    public string? Pin { get; set; }

    /// <summary>Gets or sets a value indicating whether the SIM is open.</summary>
    public bool Open { get; set; }

    /// <summary>Gets the PINs that were tried.</summary>
    public ConcurrentQueue<string> Tried { get; } = [];

    /// <summary>Gets or sets a value indicating whether there is a SIM.</summary>
    public bool HasSim { get; set; } = true;

    /// <summary>Gets or sets the answer to <c>AT+CREG?</c>.</summary>
    public string Registration { get; set; } = "0,1";

    /// <summary>Gets or sets the answer to <c>AT+CEREG?</c>.</summary>
    public string DataRegistration { get; set; } = "0,0";

    /// <summary>Gets or sets the signal, 0 to 31 or 99.</summary>
    public int Signal { get; set; } = 20;

    /// <summary>Gets or sets what is said instead of the reference of a message.</summary>
    public string? Refusal { get; set; }

    /// <summary>Gets or sets a command that is never answered.</summary>
    public string? Silent { get; set; }

    /// <summary>Gets a task that ends with the first command that is not answered.</summary>
    public Task Unanswered => _unanswered.Task;

    /// <summary>Gets the messages that were taken.</summary>
    public ConcurrentQueue<TakenSms> Taken { get; } = [];

    /// <summary>Gets the commands, without bodies.</summary>
    public ConcurrentQueue<string> Commands { get; } = [];

    /// <summary>Gets the most connections that were open at once.</summary>
    public int MostConnected { get; private set; }

    /// <summary>Puts the texts of the parts of each message together.</summary>
    /// <returns>The number and the text of each.</returns>
    public IReadOnlyList<(string To, string Text)> Messages() =>
        [.. Taken.GroupBy(p => p.Reference is { } r ? (object)(p.To, r) : p).Where(g => g.Count() == g.First().Parts).Select(g => (g.First().To, string.Concat(g.OrderBy(p => p.Part).Select(p => p.Text))))];

    /// <summary>Drops every connection, as a gateway does that starts again.</summary>
    public void Drop()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
    }

    /// <summary>Answers on a line until it ends.</summary>
    /// <param name="line">The line.</param>
    /// <returns>A task that ends with the line.</returns>
    public async Task ServeAsync(Stream line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var (echo, body, said) = (true, false, new StringBuilder());
        var buffer = new byte[64];
        async Task Say(string text) => await line.WriteAsync(Encoding.Latin1.GetBytes(text), _stop.Token).ConfigureAwait(false);
        try
        {
            while (await line.ReadAsync(buffer, _stop.Token).ConfigureAwait(false) is > 0 and var count)
            {
                foreach (var c in Encoding.Latin1.GetString(buffer, 0, count))
                {
                    if (c == '\u001B')
                    {
                        (body, _) = (false, said.Clear());
                    }
                    else if (body && c == '\u001A')
                    {
                        body = false;
                        await Say(Take(said.ToString())).ConfigureAwait(false);
                        said.Clear();
                    }
                    else if (!body && c == '\r')
                    {
                        var command = said.ToString().Trim();
                        said.Clear();
                        Commands.Enqueue(command);
                        if (echo)
                        {
                            await Say(command + "\r").ConfigureAwait(false);
                        }

                        if (Silent is { } silent && command.StartsWith(silent, StringComparison.Ordinal))
                        {
                            _unanswered.TrySetResult();
                            continue;
                        }

                        echo &= command != "ATE0";
                        body = command.StartsWith("AT+CMGS=", StringComparison.Ordinal);
                        await Say(body ? "\r\n> " : Answer(command)).ConfigureAwait(false);
                    }
                    else
                    {
                        said.Append(c);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The line is gone.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        Drop();
        await _accepting.ConfigureAwait(false);
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                _clients.Add(client);
                MostConnected = Math.Max(MostConnected, Interlocked.Increment(ref _connected));
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        await ServeAsync(client.GetStream()).ConfigureAwait(false);
                    }

                    Interlocked.Decrement(ref _connected);
                });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // stopped
        }
    }

    private string Answer(string command)
    {
        const string ok = "\r\nOK\r\n";
        string Line(string text) => "\r\n" + text + "\r\n" + ok;
        var locked = Pin is not null && !Open;
        if (command.StartsWith("AT+CPIN=", StringComparison.Ordinal))
        {
            var pin = command[8..].Trim('"');
            Tried.Enqueue(pin);
            Open = pin == Pin;
            return Open ? ok : "\r\n+CME ERROR: 16\r\n";
        }

        return command switch
        {
            "AT" or "ATE0" or "AT+CMEE=1" or "AT+CMGF=0" => ok,
            "AT+CPIN?" when !HasSim => "\r\n+CME ERROR: 10\r\n",
            "AT+CPIN?" => Line(!locked ? "+CPIN: READY" : Tried.Count(p => p != Pin) >= 3 ? "+CPIN: SIM PUK" : "+CPIN: SIM PIN"),
            "AT+CREG?" => "\r\n+CMTI: \"SM\",3\r\n" + Line("+CREG: " + Registration), // Something nobody asked for comes first.
            "AT+CEREG?" => Line("+CEREG: " + DataRegistration),
            "AT+CSQ" => Line($"+CSQ: {Signal},99"),
            _ => "\r\nERROR\r\n",
        };
    }

    private string Take(string hex)
    {
        if (Refusal is { } refusal)
        {
            return "\r\n" + refusal + "\r\n";
        }

        Taken.Enqueue(Read(Convert.FromHexString(hex)));
        return $"\r\n+CMGS: {Taken.Count}\r\n\r\nOK\r\n";
    }

    /// <summary>Reads an SMS-SUBMIT (3GPP TS 23.040); of the alphabet it knows the characters that have the code of ASCII, and the euro.</summary>
    private static TakenSms Read(byte[] pdu)
    {
        var at = 1 + pdu[0];
        var first = pdu[at];
        at += 2;
        var digits = pdu[at];
        at += 2;
        var number = new StringBuilder("+");
        for (var i = 0; i < digits; i++)
        {
            number.Append(((pdu[at + (i / 2)] >> (i % 2 * 4)) & 0xF).ToString(CultureInfo.InvariantCulture));
        }

        at += ((digits + 1) / 2) + 1;
        var (wide, length) = (pdu[at] == 8, (int)pdu[at + 2]);
        var data = pdu[(at + 3)..];
        var header = (first & 0x40) != 0 ? data[..(data[0] + 1)] : [];
        var text = new StringBuilder();
        if (wide)
        {
            text.Append(Encoding.BigEndianUnicode.GetString(data, header.Length, length - header.Length));
        }
        else
        {
            for (var i = ((header.Length * 8) + 6) / 7; i < length; i++)
            {
                var bit = i * 7;
                var pair = data[bit / 8] | ((bit / 8) + 1 < data.Length ? data[(bit / 8) + 1] << 8 : 0);
                text.Append((char)((pair >> (bit % 8)) & 0x7F));
            }

            text.Replace("\u001Be", "€");
        }

        return new TakenSms(number.ToString(), text.ToString(), header.Length > 0 ? header[3] : null, header.Length > 0 ? header[5] : 1, header.Length > 0 ? header[4] : 1);
    }
}
