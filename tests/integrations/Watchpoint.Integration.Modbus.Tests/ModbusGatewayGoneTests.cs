using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Modbus.Tests;

/// <summary>A gateway that goes away without closing the link (C-MODBUS §4, #928).</summary>
public sealed class ModbusGatewayGoneTests : IAsyncDisposable
{
    private const string OnePoint = """
        { "id": "one", "name": { "en": "One" }, "devices": [ { "key": "door-{0}", "type": "ac.door", "points": [ { "property": "state", "table": "coil", "address": 0, "dataType": "bit" } ] } ] }
        """;

    private const string NoPoint = """
        { "id": "none", "name": { "en": "None" }, "devices": [ { "key": "door-{0}", "type": "ac.door", "points": [] } ] }
        """;

    private readonly List<string> _files = [];
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly TestLogCollector _logs = new();
    private TestConnectorContext? _context;
    private ModbusConnector? _connector;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MODB_U_034_A_gateway_that_goes_silent_and_takes_no_new_link_is_disconnected_with_the_reason()
    {
        var server = new ModbusTestServer();
        await StartAsync(server.Port, OnePoint, 1, 2);
        await UntilAsync(() => _context!.Sink.Properties.Count >= 2, "both units read");

        // Power or cable: the link looks open, and nobody is there.
        server.Answers = (_, _) => false;
        server.StopListening();
        await UntilAsync(() => Lost().Any(), "the loss is said");
        Lost().First().Message!.Key.ShouldBe("connection.unreachable");
        Reports(ConnectionStatus.Connected).ShouldBe(1);

        await server.DisposeAsync();
        await using var back = new ModbusTestServer(port: server.Port);
        await UntilAsync(() => Reports(ConnectionStatus.Connected) == 2, "connected again");
    }

    [Fact]
    public async Task MODB_U_035_A_gateway_that_forgot_the_link_is_read_over_a_new_one_and_stays_connected()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, OnePoint, 1);
        await UntilAsync(() => _context!.Sink.Properties.Count >= 1, "read");

        // Off and on again, too fast for anybody to see: it knows nothing of the first link.
        server.Answers = (link, _) => link > 1;
        await UntilAsync(() => server.Links == 2, "a new link");
        var before = _context!.Sink.Properties.Count;
        await UntilAsync(() => _context.Sink.Properties.Count > before, "read again");
        Lost().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MODB_U_036_A_unit_that_is_off_does_not_cut_the_link_of_the_others(bool gatewaySaysSo)
    {
        await using var server = new ModbusTestServer();
        server.Answers = (_, unit) => unit == 1 || gatewaySaysSo;
        server.ExceptionOf = unit => unit != 1 ? (byte)0x0B : null;

        // Alone behind the gateway, its answer "the unit does not answer" has to do.
        await StartAsync(server.Port, OnePoint, gatewaySaysSo ? [2] : [1, 2]);
        var enough = (gatewaySaysSo ? 1 : 2) * ModbusConnector.SilentRequests * 2;
        await UntilAsync(() => server.RequestCount >= enough, "asked often enough");

        server.Links.ShouldBe(1);
        Lost().ShouldBeEmpty();
    }

    [Fact]
    public async Task MODB_U_037_Where_nothing_is_read_a_link_the_gateway_closes_is_noticed()
    {
        var server = new ModbusTestServer();
        await StartAsync(server.Port, NoPoint, 1);
        await UntilAsync(() => server.Links == 1, "connected");
        server.RequestCount.ShouldBe(0);

        await server.DisposeAsync();
        await UntilAsync(() => Lost().Any(), "the loss is said");
    }

    [Fact]
    public async Task MODB_U_038_A_unit_that_says_nothing_is_warned_of_once_until_it_answers_again()
    {
        const int silent = 5231;
        await using var server = new ModbusTestServer { Answers = (_, _) => false };
        await StartAsync(server.Port, OnePoint, 1);
        await UntilAsync(() => server.Links == 3, "two new links");
        _logs.WithEventId(silent).ShouldHaveSingleItem();

        server.Answers = (_, _) => true;
        await UntilAsync(() => _context!.Sink.Properties.Count > 0, "read");
        server.Answers = (_, _) => false;
        await UntilAsync(() => _logs.WithEventId(silent).Count() == 2, "said again");
    }

    [Fact]
    public async Task MODB_U_039_The_gateway_is_unknown_while_the_link_is_lost_and_online_with_it()
    {
        var server = new ModbusTestServer();
        await StartAsync(server.Port, OnePoint, 1);
        var gateway = (await _connector!.DescribeAsync(Ct)).Servers.Single(s => s.ParentNativeId is null).NativeId;
        Connectivity? Last() => _context!.Sink.ServerHealths.LastOrDefault(h => h.ServerNativeId == gateway)?.Connectivity;
        await UntilAsync(() => Last() == Connectivity.Online, "online with the first link");

        await server.DisposeAsync();
        await UntilAsync(() => Last() == Connectivity.Unknown, "unknown without a link");

        await using var back = new ModbusTestServer(port: server.Port);
        await UntilAsync(() => Last() == Connectivity.Online, "online again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MODB_U_040_A_unit_that_is_off_is_warned_of_once_and_said_to_be_back(bool gatewaySaysSo)
    {
        const int off = 5202, back = 5233, stillOff = 5234;
        await using var server = new ModbusTestServer();
        var on = false;
        server.Answers = (_, unit) => unit == 1 || gatewaySaysSo || Volatile.Read(ref on);
        server.ExceptionOf = unit => unit != 1 && gatewaySaysSo && !Volatile.Read(ref on) ? (byte)0x0B : null;
        await StartAsync(server.Port, OnePoint, 1, 2);
        await UntilAsync(() => _logs.WithEventId(stillOff).Count() >= 3, "asked again and again");
        _logs.WithEventId(off).ShouldHaveSingleItem().RenderedMessage.ShouldContain("unit 2");
        _logs.WithEventId(back).ShouldBeEmpty();

        Volatile.Write(ref on, true);
        await UntilAsync(() => _logs.WithEventId(back).Any(), "it is back");
        Volatile.Write(ref on, false);
        await UntilAsync(() => _logs.WithEventId(off).Count() == 2, "off again");
        _logs.WithEventId(back).ShouldHaveSingleItem().RenderedMessage.ShouldContain("unit 2");
    }

    [Fact]
    public async Task MODB_U_041_A_stop_says_of_no_unit_that_it_is_off()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, OnePoint, 1);
        await UntilAsync(() => _context!.Sink.Properties.Count > 0, "read");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await _connector!.RefreshAsync(RefreshScope.All, cancelled.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled, as asked.
        }

        _logs.WithEventId(5202).ShouldBeEmpty();
    }

    private IEnumerable<(ConnectionStatus Status, ConnectorMessage? Message)> Lost() =>
        _context!.Health.History.Where(h => h.Status == ConnectionStatus.Disconnected).Select(h => (h.Status, h.Reason));

    private int Reports(ConnectionStatus status) => _context!.Health.History.Count(h => h.Status == status);

    private Task UntilAsync(Func<bool> condition, string because) => Eventually.UntilAsync(
        () =>
        {
            // Less than the minute after which a working connection says again that it is connected.
            _time.Advance(TimeSpan.FromMilliseconds(600));
            return condition();
        },
        because: because,
        ct: Ct);

    private async Task StartAsync(int port, string template, params int[] units)
    {
        var settings = JsonSerializer.SerializeToElement(new
        {
            host = "127.0.0.1",
            port,
            requestTimeoutMs = 100,
            units = units.Select(u => new { unitId = u, template = Write(template.Replace("{0}", $"{u}", StringComparison.Ordinal)) }).ToArray(),
        });
        _context = new TestConnectorContext(settings, _time, new Dictionary<string, string>(), new TestLoggerFactory(_logs));
        _connector = new ModbusConnector { ReadTemplate = File.ReadAllText };
        (await _connector.InitializeAsync(_context, Ct)).IsSuccess.ShouldBeTrue();
        await _connector.StartAsync(Ct);
    }

    private string Write(string template)
    {
        var path = Path.Combine(Path.GetTempPath(), $"modbus-gone-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, template);
        _files.Add(path);
        return path.Replace("\\", "/", StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connector is not null)
        {
            await _connector.DisposeAsync();
        }

        _context?.Dispose();
        _files.ForEach(File.Delete);
    }
}
