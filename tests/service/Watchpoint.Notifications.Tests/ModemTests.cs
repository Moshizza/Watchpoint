using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Testing.Sms;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>SMS through a GSM modem (spec NOT §9.2), against a stand-in: no real modem was tried.</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class ModemTests : IAsyncDisposable
{
    private const string Phone = "+46708251358";
    private readonly NotificationsHarness _h = new();
    private readonly FakeModem _modem = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Long => TimeSpan.FromSeconds(30);

    private ModemSettings OverTcp => new(Host: "127.0.0.1", TcpPort: _modem.Port);

    [Fact]
    public void NOT_U_045_A_PDU_in_the_GSM_alphabet()
    {
        // The usual example of the literature (hellohello to +46708251358), with our validity of one day.
        var pdu = PduEncoder.Encode(Phone, "hellohello", 0).ShouldHaveSingleItem();
        pdu.ShouldBe(new SmsPdu("0011000B916407281553F80000A70AE8329BFD4697D9EC37", 23));

        // An even number of digits, and a character of the extension: ESC and its code.
        PduEncoder.Encode("+212600000001", "€", 0).ShouldHaveSingleItem().Hex.ShouldBe("0011000C911262000000100000A7029B32");

        foreach (var c in SmsSegments.Extension)
        {
            var hex = PduEncoder.Encode(Phone, c.ToString(), 0)[0].Hex;
            (Convert.ToInt32(hex[^4..^2], 16) & 0x7F).ShouldBe(0x1B, $"U+{(int)c:X4}");
        }
    }

    [Fact]
    public async Task NOT_U_046_Arabic_and_long_texts_in_parts()
    {
        PduEncoder.Encode(Phone, "نار", 0).ShouldHaveSingleItem().Hex.ShouldEndWith("0008A706064606270631");
        var parts = PduEncoder.Encode(Phone, new string('ن', 71), 0xAB);
        parts.Select(p => p.Hex[30..42]).ShouldBe(["050003AB0201", "050003AB0202"]);
        parts.ShouldAllBe(p => p.Hex.StartsWith("0051", StringComparison.Ordinal) && p.Length == (p.Hex.Length / 2) - 1);

        // Read again by somebody else: nothing is lost where a part ends, also not half of a character.
        await ModemAsync(OverTcp);
        string[] texts =
        [
            new('a', 160), string.Concat(Enumerable.Range(0, 400).Select(i => (char)('a' + (i % 26)))), new string('b', 152) + "€" + new string('c', 30), string.Concat(Enumerable.Repeat("إنذار: باب مفتوح ", 9)),
            "ن" + string.Concat(Enumerable.Repeat("🔥", 60)),
        ];
        using var channel = await ChannelAsync();
        foreach (var text in texts)
        {
            (await SendAsync(channel, text)).Outcome.ShouldBe(DeliveryOutcome.Sent);
        }

        _modem.Messages().Select(m => m.Text).ShouldBe(texts, ignoreOrder: true);
        _modem.Taken.Count.ShouldBe(1 + 3 + 2 + 3 + 2);
        texts.Sum(t => SmsSegments.Of(t).Segments).ShouldBe(_modem.Taken.Count);
        _modem.Taken.Select(t => t.To).Distinct().ShouldBe([Phone]);
    }

    [Fact]
    public async Task NOT_U_047_The_start_of_a_modem_and_what_can_be_wrong()
    {
        var pin = _h.Vault.Add("1234");
        await ModemAsync(OverTcp, pin);
        _modem.Pin = "1234";
        using (var channel = await ChannelAsync())
        {
            (await channel.CheckAsync(Ct)).ShouldBe(new ModemState(ModemStatus.Ready, 64));
            _modem.Commands.ShouldBe(["AT", "ATE0", "AT+CMEE=1", "AT+CPIN?", "AT+CPIN=\"1234\"", "AT+CPIN?", "AT+CREG?", "AT+CSQ", "AT+CMGF=0"]);
            (await SendAsync(channel, "one")).ShouldBe(DeliveryResult.Sent("1"));

            // What the network says of the number is final, everything else passes. Never the number or the text.
            foreach (var (refusal, outcome, error) in new[]
            {
                ("+CMS ERROR: 28", DeliveryOutcome.Permanent, "modem 28"), ("+CMS ERROR: 38", DeliveryOutcome.Transient, "modem 38"), ("+CMS ERROR: 500", DeliveryOutcome.Transient, "modem 500"),
                ("ERROR", DeliveryOutcome.Transient, "modem error"),
            })
            {
                _modem.Refusal = refusal;
                var result = await SendAsync(channel, "two");
                (result.Outcome, result.Error).ShouldBe((outcome, error));
            }

            _modem.Refusal = null;
            foreach (var (registration, data, signal, state) in new[]
            {
                ("0,2", "0,0", 99, new ModemState(ModemStatus.NoNetwork)), ("0,5", "0,0", 31, new ModemState(ModemStatus.Ready, 100)), ("0,0", "2,1,\"1A\",\"2B\"", 3, new ModemState(ModemStatus.Ready, 9)),
            })
            {
                (_modem.Registration, _modem.DataRegistration, _modem.Signal) = (registration, data, signal);
                (await channel.CheckAsync(Ct)).ShouldBe(state);
            }

            _modem.HasSim = false;
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.NoSim);
            (await SendAsync(channel, "three")).Error.ShouldBe("modem noSim");
            _modem.HasSim = true;
        }

        _modem.Open = false;
        await ModemAsync(OverTcp);
        using (var channel = await ChannelAsync())
        {
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.PinMissing);
        }

        _modem.Tried.Count.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_116_A_wrong_PIN_is_tried_once()
    {
        _modem.Pin = "1234";
        var wrong = _h.Vault.Add("9999");
        await ModemAsync(OverTcp, wrong);
        for (var i = 0; i < 5; i++)
        {
            // Each time as after a restart, and once from another node.
            using var channel = await ChannelAsync(i == 3 ? _h.Desk("server-2") : null);
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.PinRefused);
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.PinRefused);
        }

        _modem.Tried.ShouldBe(["9999"]); // Three wrong ones block the SIM.

        // What cannot be a PIN is not tried at all; a new one is, and later again when the modem starts anew.
        await ModemAsync(OverTcp, _h.Vault.Add("12\"34"));
        using (var channel = await ChannelAsync())
        {
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.PinRefused);
        }

        _modem.Tried.Count.ShouldBe(1);
        await ModemAsync(OverTcp, _h.Vault.Add("1234"));
        for (var i = 0; i < 3; i++)
        {
            _modem.Open = false;
            using var channel = await ChannelAsync();
            (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.Ready);
        }

        _modem.Tried.ShouldBe(["9999", "1234", "1234", "1234"]);
    }

    [Fact]
    public async Task NOT_U_048_A_modem_that_does_not_answer_and_one_command_at_a_time()
    {
        await ModemAsync(OverTcp);
        using var channel = await ChannelAsync();
        (await SendAsync(channel, "one")).Outcome.ShouldBe(DeliveryOutcome.Sent);

        // It takes the command and says nothing: after the time for it the line is closed, the message is tried again.
        _modem.Silent = "AT+CMGS";
        var sending = SendAsync(channel, "two");
        await _modem.Unanswered.WaitAsync(Long, Ct);
        (await channel.CheckAsync(Ct)).ShouldBeNull("it is busy");
        sending.IsCompleted.ShouldBeFalse();
        _h.Clock.Advance(TimeSpan.FromSeconds(61));
        (await sending.WaitAsync(Long, Ct)).ShouldBe(DeliveryResult.Transient("modem silent"));
        _modem.Silent = null;
        (await SendAsync(channel, "two")).Outcome.ShouldBe(DeliveryOutcome.Sent);

        // Twenty at once, the long ones too: the modem gets one after the other.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => SendAsync(channel, $"{i} " + new string('x', i * 20))));
        _modem.Messages().Count.ShouldBe(22);
        _modem.MostConnected.ShouldBeLessThanOrEqualTo(2, "the old line and the new one");

        // Dropped by the gateway: found out at the next message, which goes out with the one after it.
        _modem.Drop();
        (await SendAsync(channel, "three")).Outcome.ShouldBe(DeliveryOutcome.Transient);
        (await SendAsync(channel, "three")).Outcome.ShouldBe(DeliveryOutcome.Sent);
    }

    [Fact]
    public async Task NOT_U_050_A_modem_behind_a_gateway_that_is_not_there()
    {
        await ModemAsync(new ModemSettings(Host: "127.0.0.1", TcpPort: 1));
        using var channel = await ChannelAsync();
        (await channel.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.Unreachable);
        (await SendAsync(channel, "x")).ShouldBe(DeliveryResult.Transient("modem unreachable"));
        await ModemAsync(new ModemSettings("server-1", "/dev/ttyDoesNotExist"));
        using var serial = await ChannelAsync();
        (await serial.CheckAsync(Ct))!.Status.ShouldBe(ModemStatus.Unreachable);
    }

    [Fact]
    public async Task NOT_U_117_A_modem_at_a_serial_port()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a pseudo-terminal");
        using var terminal = new PseudoTerminal();
        var serving = _modem.ServeAsync(terminal.Stream);
        await ModemAsync(new ModemSettings("server-1", terminal.Name, 9600));
        using (var channel = await ChannelAsync())
        {
            (await SendAsync(channel, "Door forced")).ShouldBe(DeliveryResult.Sent("1"));
            (await SendAsync(channel, new string('ن', 100))).Outcome.ShouldBe(DeliveryOutcome.Sent);
        }

        _modem.Messages().Select(m => m.Text).ShouldBe(["Door forced", new string('ن', 100)]);
        GC.KeepAlive(serving);
    }

    [Fact]
    public async Task NOT_U_118_One_node_uses_a_modem()
    {
        var other = _h.Desk("server-2");
        await ModemAsync(new ModemSettings("SERVER-2", "/dev/ttyUSB0"));

        // The port belongs to its node. Right after the start the other one just waits.
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);
        (await _h.Modems.TurnAsync("email", Ct)).ShouldBe(Turn.Mine, "no modem: every node sends");
        (await other.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
        for (var i = 0; i < 10; i++)
        {
            _h.Clock.Advance(TimeSpan.FromSeconds(30));
            (await other.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
            (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);
        }

        _h.Clock.Advance(ModemDesk.Hold + TimeSpan.FromSeconds(1));
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Nobody);
        (await _h.Admin.TestAsync("modem", Phone, UserId.New(), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.ModemNotReady);

        // A gateway goes to whoever comes first, and at once to the next one when that node stops.
        await ModemAsync(OverTcp);
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
        (await other.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);
        await _h.Modems.ReleaseAsync(Ct);
        (await other.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);

        // It dies: the other one goes on after two minutes.
        _h.Clock.Advance(ModemDesk.Hold + TimeSpan.FromSeconds(1));
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
        (await other.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);
    }

    [Fact]
    public async Task NOT_U_119_The_node_with_the_modem_is_away()
    {
        await _h.AddChannelsAsync();
        await ModemAsync(new ModemSettings("server-2", "/dev/ttyUSB0"));
        var contact = ContactId.New();
        await _h.Config.SaveContactAsync(contact, new ContactDocument("Ada", "ada@example.com", Phone, "en", "UTC", [ChannelKind.Sms], null), null, Ct);
        async Task SendAsync(NotificationPriority priority) => await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Contact(contact)], priority, AlarmModelJson(),
            context: new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"), AlarmId.New())), Ct);
        await SendAsync(NotificationPriority.Critical);
        await SendAsync(NotificationPriority.Normal);
        (await _h.Worker.RunOnceAsync("modem", Ct)).ShouldBe(0, "the other node may still come");
        _h.Clock.Advance(ModemDesk.Hold + TimeSpan.FromSeconds(1));
        await _h.Worker.RunOnceAsync("modem", Ct);
        await _h.Worker.RunOnceAsync("email-default", Ct);

        // Critical: the e-mail at once. The other one waits for its next try. No quota is used up.
        _h.Delivered.ShouldHaveSingleItem().Message.Address.ShouldBe("ada@example.com");
        var sms = (await _h.MessagesAsync()).Where(m => m.Channel == (short)ChannelKind.Sms).OrderByDescending(m => m.Priority).ToList();
        sms.ShouldAllBe(m => m.Error == NotificationErrors.ModemNotReady);
        sms.Select(m => (MessageStatus)m.Status).ShouldBe([MessageStatus.Failed, MessageStatus.Queued], ignoreOrder: true);
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.QuotaCounters.Count(c => c.Count > 0).ShouldBe(3, "the hour, the day and the address of the e-mail");
    }

    [Fact]
    public async Task NOT_U_049_The_state_of_a_modem_for_health_and_one_event_an_hour()
    {
        await ModemAsync(OverTcp);
        (await _h.Modems.ModemsAsync(Ct)).ShouldBeEmpty();
        await _h.Modems.RunOnceAsync(Ct);
        (await _h.Modems.ModemsAsync(Ct)).ShouldBe([new ModemReading("modem", "ready", 64)]);
        _modem.Registration = "0,3";
        await _h.Modems.RunOnceAsync(Ct);
        (await _h.Modems.ModemsAsync(Ct)).ShouldBe([new ModemReading("modem", "noNetwork", 64)]);
        _h.Events.Kinds.ShouldBeEmpty("at the second look");
        for (var i = 0; i < 4; i++)
        {
            await _h.Modems.RunOnceAsync(Ct);
        }

        _h.Events.Kinds.ShouldBe([ModemDesk.EventKind]);
        _h.Clock.Advance(TimeSpan.FromHours(1));

        // The other node sees that this one is away; a channel that is switched off is no fault.
        await _h.Desk("server-2").RunOnceAsync(Ct);
        _h.Events.Kinds.Count.ShouldBe(2);
        await ModemAsync(new ModemSettings("server-3", "/dev/ttyUSB0"));
        _h.Clock.Advance(ModemDesk.Hold + TimeSpan.FromSeconds(1));
        await _h.Modems.RunOnceAsync(Ct);
        (await _h.Modems.ModemsAsync(Ct)).Single().Status.ShouldBe("nodeAway");
        await ModemAsync(OverTcp, enabled: false);
        (await _h.Modems.ModemsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_120_The_settings_of_a_modem()
    {
        var validator = new ChannelValidator(_h.Vault);
        async Task<string[]> Problems(ModemSettings? modem, SecretId? pin = null) =>
            [.. (await validator.ValidateAsync(Document(modem, pin), Ct)).Select(p => p.Path["/sms/".Length..] + ":" + p.Reason)];
        (await Problems(null)).ShouldBe(["modem:missing"]);
        (await Problems(new ModemSettings("server-1", "/dev/ttyUSB0"), _h.Vault.Add("1234"))).ShouldBeEmpty();
        (await Problems(new ModemSettings("server-1", "/dev/serial/by-id/usb-Modem_1-if00-port0"))).ShouldBeEmpty();
        (await Problems(new ModemSettings("server-1", "COM12", FlowControl: "hardware", Parity: "even"))).ShouldBeEmpty();
        (await Problems(OverTcp)).ShouldBeEmpty();
        (await Problems(new ModemSettings(Port: "ttyUSB0", Baud: 1, Parity: "x", FlowControl: "x"))).ShouldBe(
            ["modem/node:missing", "modem/port:serial_port", "modem/baud:out_of_range", "modem/parity:unsupported", "modem/flowControl:unsupported"]);
        foreach (var port in new[] { "/dev/../etc/passwd", "/etc/passwd", "COM0", "/dev/ttyUSB0\n" })
        {
            (await Problems(new ModemSettings("server-1", port))).ShouldBe(["modem/port:serial_port"]);
        }

        (await Problems(new ModemSettings("server-1", "COM1", Host: "a b", TcpPort: 0))).ShouldBe(["modem/host:host", "modem/tcpPort:out_of_range", "modem/port:with_host"]);
        (await Problems(OverTcp, SecretId.New())).ShouldBe(["secret:secret_not_found"]);

        // The PIN goes only to the modem it was entered for.
        var pin = _h.Vault.Add("1234");
        ChannelSecrets.AskAgain(Document(OverTcp, pin), Document(OverTcp with { Host = "10.0.0.9" }, pin), []).Select(p => p.Path).ShouldBe(["/sms/secret"]);
        ChannelSecrets.AskAgain(Document(OverTcp, pin), Document(OverTcp with { Baud = 9600 }, pin), []).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_121_A_modem_belongs_to_one_channel()
    {
        var serial = new ModemSettings("server-1", "/dev/ttyUSB0");
        static IEnumerable<string> Used(ModemSettings mine, params ModemSettings[] others) =>
            ModemDesk.AlreadyUsed(Document(mine), others.Select(o => Document(o, enabled: false))).Select(p => p.Path + ":" + p.Reason);
        Used(serial).ShouldBeEmpty();
        foreach (var same in new[] { serial, serial with { Node = " SERVER-1 ", Baud = 9600 }, serial with { Node = Guid.NewGuid().ToString() } })
        {
            // A node can be written by its name or its id: that may be the same one.
            Used(serial, OverTcp, same).ShouldBe(["/sms/modem:modem_in_use"]);
        }

        Used(serial, serial with { Port = "/dev/ttyUSB1" }, serial with { Node = "server-2" }, OverTcp).ShouldBeEmpty();
        Used(OverTcp, OverTcp with { Host = OverTcp.Host!.ToUpperInvariant() }).ShouldBe(["/sms/modem:modem_in_use"]);
        Used(OverTcp, OverTcp with { TcpPort = OverTcp.TcpPort + 1 }, serial).ShouldBeEmpty();
        ModemDesk.AlreadyUsed(new ChannelDocument("x", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c")), [Document(serial)]).ShouldBeEmpty();

        // In a draft, what the draft does to the other channels counts.
        await ModemAsync(serial);
        var type = new ChannelObjectType(_h.Config, new ChannelValidator(_h.Vault));
        var second = Entry(Guid.CreateVersion7(), Document(serial) with { InstanceId = "second" });
        async Task<string?[]> Draft(DraftEntry entry, params DraftEntry[] others) => [.. (await type.ValidateAsync(entry, new Draft([entry, .. others]), Ct)).Select(p => p.Path)];
        DraftEntry Entry(Guid id, ChannelDocument? document) => new(Guid.NewGuid(), new ConfigObjectRef(type.Type, id), document is null ? EntryOperation.Delete : EntryOperation.Update, 1,
            document is null ? null : NotificationsJson.ToElement(document), _h.Clock.GetUtcNow());
        (await Draft(second)).ShouldBe(["/sms/modem"]);
        (await Draft(second, Entry(_id, null))).ShouldBeEmpty("the other channel goes");
        (await Draft(second, Entry(_id, Document(OverTcp)))).ShouldBeEmpty("the other channel gets another modem");
        (await Draft(second, Entry(_id, Document(OverTcp)), Entry(Guid.CreateVersion7(), Document(serial)))).ShouldBe(["/sms/modem"]);
        (await Draft(Entry(_id, Document(serial, enabled: false)))).ShouldBeEmpty("its own modem");
    }

    [Fact]
    public async Task NOT_U_122_A_node_that_starts_again_has_its_serial_port_at_once()
    {
        var before = _h.Desk("server-2");
        await ModemAsync(new ModemSettings("server-2", "/dev/ttyUSB0"));
        (await before.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);

        // It dies and starts again.
        var after = _h.Desk("server-2");
        (await after.TurnAsync("modem", Ct)).ShouldBe(Turn.Mine);
        (await _h.Modems.TurnAsync("modem", Ct)).ShouldBe(Turn.Other);

        // A gateway may have gone to another node meanwhile.
        await ModemAsync(OverTcp);
        (await _h.Desk("server-2").TurnAsync("modem", Ct)).ShouldBe(Turn.Other);
    }

    private sealed record Draft(IReadOnlyCollection<DraftEntry> Entries) : IDraftView
    {
        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }

    public async ValueTask DisposeAsync()
    {
        await _modem.DisposeAsync();
        _h.Dispose();
    }

    private static ChannelDocument Document(ModemSettings? modem, SecretId? pin = null, bool enabled = true) => new("modem", ChannelKind.Sms, enabled, Sms: new SmsSettings("modem", Secret: pin, Modem: modem));

    private readonly Guid _id = Guid.CreateVersion7();

    private Task<Result> ModemAsync(ModemSettings modem, SecretId? pin = null, bool enabled = true) => _h.Config.SaveChannelAsync(_id, Document(modem, pin, enabled), Ct);

    /// <summary>The channel as after a start.</summary>
    private async Task<GsmModemChannel> ChannelAsync(ModemDesk? desk = null) => new((await _h.Config.GetAsync(Ct)).Channels["modem"], desk ?? _h.Modems, _h.Clock, _h.Vault);

    private static Task<DeliveryResult> SendAsync(GsmModemChannel channel, string text) =>
        channel.SendAsync(new ChannelMessage(Guid.CreateVersion7(), Phone, "Ada", null, text, null, "en", NotificationPriority.Critical), Ct).AsTask();
}

/// <summary>A pseudo-terminal of Linux: a serial port without a wire.</summary>
internal sealed partial class PseudoTerminal : IDisposable
{
    private const int ReadWriteNoControl = 2 | 0x100;

    public PseudoTerminal()
    {
        var handle = Open(ReadWriteNoControl);
        var name = new byte[128];
        if (handle < 0 || Grant(handle) != 0 || Unlock(handle) != 0 || NameOf(handle, name, name.Length) != 0)
        {
            throw new IOException("no pseudo-terminal: " + Marshal.GetLastPInvokeError());
        }

        Name = Encoding.ASCII.GetString(name.AsSpan(0, Array.IndexOf(name, (byte)0)));
        Stream = new FileStream(new SafeFileHandle(handle, ownsHandle: true), FileAccess.ReadWrite, 0);
    }

    public string Name { get; }

    public Stream Stream { get; }

    public void Dispose() => Stream.Dispose();

    [LibraryImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
    private static partial int Open(int flags);

    [LibraryImport("libc", EntryPoint = "grantpt", SetLastError = true)]
    private static partial int Grant(int handle);

    [LibraryImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
    private static partial int Unlock(int handle);

    [LibraryImport("libc", EntryPoint = "ptsname_r", SetLastError = true)]
    private static partial int NameOf(int handle, [Out] byte[] name, nint length);
}
