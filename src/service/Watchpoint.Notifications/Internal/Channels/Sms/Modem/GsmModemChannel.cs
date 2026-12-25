using System.Globalization;
using System.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Sms.Modem;

/// <summary>What a modem is ready for (spec NOT §9.2).</summary>
/// <param name="Status">One of <see cref="ModemStatus"/>.</param>
/// <param name="Signal">The signal in percent, when the modem knows it.</param>
internal sealed record ModemState(string Status, int? Signal = null);

/// <summary>The states of a modem, as health, the event and the timeline name them.</summary>
internal static class ModemStatus
{
    public const string Ready = "ready", Unreachable = "unreachable", Silent = "silent", NoSim = "noSim", PinMissing = "pinMissing", PinRefused = "pinRefused", Blocked = "blocked",
        NoNetwork = "noNetwork", NodeAway = "nodeAway";
}

/// <summary>Remembers which PIN a SIM refused, also after a restart and for every node: a third wrong one blocks the SIM.</summary>
internal interface IPinMemory
{
    /// <summary>Notes that a PIN is about to be tried.</summary>
    /// <param name="instance">The channel instance.</param>
    /// <param name="pin">The secret; a new PIN is a new secret.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when it was tried before and not accepted.</returns>
    Task<bool> MayTryAsync(string instance, Guid pin, CancellationToken ct);

    /// <summary>Notes that the SIM is open.</summary>
    Task AcceptedAsync(string instance, CancellationToken ct);
}

/// <summary>
/// SMS through a GSM modem (spec NOT §9.2). The line stays open; after anything that is not a clear answer it is closed and the next use opens it again.
/// One message at a time: the parts of two messages do not mix.
/// </summary>
internal sealed class GsmModemChannel(StoredChannel channel, IPinMemory pins, TimeProvider time, ISecretVault? vault, Func<ModemSettings, CancellationToken, Task<ModemLine>>? open = null)
    : INotificationChannel, IDisposable
{
    private static readonly TimeSpan _open = TimeSpan.FromSeconds(10), _greeting = TimeSpan.FromSeconds(3), _command = TimeSpan.FromSeconds(30), _network = TimeSpan.FromSeconds(60);

    /// <summary>What the network says about the number itself, or about our message (3GPP TS 27.005 §3.2.5): another try would end the same way.</summary>
    private static readonly int[] _final = [1, 28, 304, 305];

    private readonly SmsSettings _settings = channel.Document.Sms!;
    private readonly SemaphoreSlim _one = new(1, 1);
    private AtCommandSession? _session;
    private byte _reference = (byte)Random.Shared.Next(256);

    public ChannelKind Kind => ChannelKind.Sms;

    public string InstanceId => channel.Document.InstanceId;

    public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await StateAsync(ct).ConfigureAwait(false);
            if (state.Status != ModemStatus.Ready || _session is not { } session)
            {
                return DeliveryResult.Transient("modem " + state.Status);
            }

            string? reference = null;
            foreach (var pdu in PduEncoder.Encode(message.Address, message.Body, _reference++))
            {
                var answer = await session.SendAsync(pdu, _network, ct).ConfigureAwait(false);
                if (!answer.Ok)
                {
                    var error = answer.Code is { } code ? "modem " + code.ToString(CultureInfo.InvariantCulture) : "modem error";
                    return answer.Code is { } c && _final.Contains(c) ? DeliveryResult.Permanent(error) : DeliveryResult.Transient(error);
                }

                reference ??= answer.Value("+CMGS:");
            }

            return DeliveryResult.Sent(reference);
        }
        catch (IOException)
        {
            // Perhaps it was sent and only the answer is missing: twice rather than never.
            return DeliveryResult.Transient("modem " + ModemStatus.Silent);
        }
        finally
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct)
    {
        var result = await SendAsync(new ChannelMessage(Guid.CreateVersion7(), address, address, null, "Test message from Watchpoint.", null, "en", NotificationPriority.Normal), ct).ConfigureAwait(false);
        return new ChannelTestResult(result.Outcome == DeliveryOutcome.Sent, result.Error);
    }

    /// <summary>Looks whether the modem is ready.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state, or <see langword="null"/> while it sends.</returns>
    public async Task<ModemState?> CheckAsync(CancellationToken ct)
    {
        if (!await _one.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return await StateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async Task<ModemState> StateAsync(CancellationToken ct)
    {
        try
        {
            if (_session is null)
            {
                try
                {
                    using var clock = new CancellationTokenSource(_open, time);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
                    _session = new AtCommandSession(await (open ?? ModemLine.OpenAsync)(_settings.Modem!, limit.Token).ConfigureAwait(false), time);
                }
                catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    return new ModemState(ModemStatus.Unreachable);
                }

                await GreetAsync(_session, ct).ConfigureAwait(false);
            }

            return await SimAsync(_session, ct).ConfigureAwait(false) is { } fault ? new ModemState(fault) : await NetworkAsync(_session, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return new ModemState(ModemStatus.Silent);
        }
    }

    /// <summary>ESC ends a message that somebody left half written. The first words may be lost while the modem finds out the speed.</summary>
    private static async Task GreetAsync(AtCommandSession session, CancellationToken ct)
    {
        await session.SendAsync("\u001BAT", _greeting, ct).ConfigureAwait(false);
        foreach (var command in new[] { "ATE0", "AT+CMEE=1" })
        {
            await session.SendAsync(command, _command, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Opens the SIM when it asks for its PIN.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private async Task<string?> SimAsync(AtCommandSession session, CancellationToken ct)
    {
        for (var tried = false; ; tried = true)
        {
            var answer = await session.SendAsync("AT+CPIN?", _command, ct).ConfigureAwait(false);
            switch (answer.Value("+CPIN:"))
            {
                case "READY":
                    await pins.AcceptedAsync(InstanceId, ct).ConfigureAwait(false);
                    return null;
                case "SIM PIN" when tried:
                    return ModemStatus.PinRefused;
                case "SIM PIN" when _settings.Secret is not { }:
                    return ModemStatus.PinMissing;
                case "SIM PIN":
                    break;
                case null:
                    return answer.Code is 14 or 515 ? ModemStatus.Silent : ModemStatus.NoSim; // 14: the SIM is busy; the next check looks again.
                default:
                    return ModemStatus.Blocked; // PUK or a lock of the network: only a person can help.
            }

            if (await PinAsync(ct).ConfigureAwait(false) is not { } pin)
            {
                return ModemStatus.PinRefused;
            }

            var id = _settings.Secret.Value.Value;
            if (!await pins.MayTryAsync(InstanceId, id, ct).ConfigureAwait(false) || !(await session.SendAsync("AT+CPIN=\"" + pin + "\"", _command, ct).ConfigureAwait(false)).Ok)
            {
                return ModemStatus.PinRefused;
            }
        }
    }

    /// <summary>The PIN, when it can be one: anything else is not sent to the SIM.</summary>
    private async Task<string?> PinAsync(CancellationToken ct)
    {
        if (vault is null || !(await vault.ReadAsync(_settings.Secret!.Value, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), "notifications.modem.pin", ct).ConfigureAwait(false))
            .TryGetValue(out var value, out _))
        {
            throw new ModemSilentException("no PIN from the vault");
        }

        using (value)
        {
            var pin = value.Use(s => Encoding.UTF8.GetString(s));
            return pin.Length is >= 4 and <= 8 && pin.All(char.IsAsciiDigit) ? pin : null;
        }
    }

    private static async Task<ModemState> NetworkAsync(AtCommandSession session, CancellationToken ct)
    {
        var registered = false;
        foreach (var kind in new[] { "CREG", "CEREG", "CGREG" })
        {
            // "+CREG: 0,1": 1 at home, 5 roaming; 6 and 7 the same, for SMS only.
            var fields = (await session.SendAsync($"AT+{kind}?", _command, ct).ConfigureAwait(false)).Value($"+{kind}:")?.Split(',');
            if (fields is { Length: > 1 } && fields[1].Trim() is "1" or "5" or "6" or "7")
            {
                registered = true;
                break;
            }
        }

        // 0 to 31; 99: not known.
        var rssi = (await session.SendAsync("AT+CSQ", _command, ct).ConfigureAwait(false)).Value("+CSQ:")?.Split(',')[0];
        int? signal = int.TryParse(rssi, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 31 ? n * 100 / 31 : null;
        if (!registered)
        {
            return new ModemState(ModemStatus.NoNetwork, signal);
        }

        return (await session.SendAsync("AT+CMGF=0", _command, ct).ConfigureAwait(false)).Ok ? new ModemState(ModemStatus.Ready, signal) : new ModemState(ModemStatus.Silent, signal);
    }

    /// <summary>Ends a use: a session that lost the thread is closed.</summary>
    private async Task ReleaseAsync()
    {
        if (_session is { } session && !session.Usable)
        {
            _session = null;
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _one.Release();
    }

    /// <summary>The registry disposes a channel when its last user is done.</summary>
    public void Dispose()
    {
        _ = _session?.DisposeAsync().AsTask();
        _session = null;
    }
}
