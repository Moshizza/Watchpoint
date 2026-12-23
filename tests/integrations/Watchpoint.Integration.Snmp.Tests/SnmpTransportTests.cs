using System.Net;
using System.Text;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Shouldly;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpTransportTests
{
    private const string SysDescr = "1.3.6.1.2.1.1.1.0";
    private const string SysName = "1.3.6.1.2.1.1.5.0";
    private const string AuthKey = "authentication-key-1";
    private const string PrivKey = "privacy-key-0001";

    internal static SnmpAgent Agent(int port, SnmpVersionCode version, int retries = 1, int timeoutMs = 1000) =>
        new("a1", "a1", "127.0.0.1", port, version, "default", [], TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(timeoutMs), retries, 10, 30, []);

    [Fact]
    public async Task SNMP_U_007_V2c_get_getnext_getbulk_and_set_round_trip_through_the_client()
    {
        await using var agent = new TestAgent();
        agent.Set(SysDescr, SnmpValue.String("Test switch"));
        agent.Set(SysName, SnmpValue.String("sw-1"));
        agent.Set("1.3.6.1.2.1.2.2.1.8.1", SnmpValue.Int(1));
        agent.Set("1.3.6.1.2.1.2.2.1.8.2", SnmpValue.Int(2));
        agent.Set("1.3.6.1.2.1.31.1.1.1.6.1", SnmpValue.Unsigned(123_456_789_012, SnmpValueType.Counter64));
        agent.Writable.Add(SysName);
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V2c), new OctetString("public"), null, null, null);
        var ct = TestContext.Current.CancellationToken;

        var get = await client.SendAsync(session, SnmpRequest.Get([SysDescr, "1.3.6.1.2.1.1.99.0", "1.3.6.1.2.1.1.1.5"]), ct);
        get.Varbinds[0].Value.Text.ShouldBe("Test switch");
        get.Varbinds[1].Value.Type.ShouldBe(SnmpValueType.NoSuchObject);
        get.Varbinds[2].Value.Type.ShouldBe(SnmpValueType.NoSuchInstance);

        var next = await client.SendAsync(session, SnmpRequest.GetNext(["1.3.6.1.2.1.2.2.1.8"]), ct);
        next.Varbinds.ShouldHaveSingleItem().Oid.ShouldBe("1.3.6.1.2.1.2.2.1.8.1");

        var bulk = await client.SendAsync(session, SnmpRequest.GetBulk(["1.3.6.1.2.1.2.2.1.8", "1.3.6.1.2.1.31.1.1.1.6"], 3), ct);
        bulk.Varbinds.Select(v => v.Oid).Take(4).ShouldBe(["1.3.6.1.2.1.2.2.1.8.1", "1.3.6.1.2.1.31.1.1.1.6.1", "1.3.6.1.2.1.2.2.1.8.2", "1.3.6.1.2.1.31.1.1.1.6.1"],
            customMessage: "GETBULK interleaves the repeated columns");
        bulk.Varbinds[1].Value.Number.ShouldBe(123_456_789_012m);

        var writer = new AgentSession(Agent(agent.Port, SnmpVersionCode.V2c), new OctetString("private"), null, null, null);
        var set = await client.SendAsync(writer, SnmpRequest.Set([new SnmpVarbind(SysName, SnmpValue.String("sw-renamed"))]), ct);
        set.ErrorStatus.ShouldBe(SnmpErrorStatus.NoError);
        agent.Get(SysName)!.Text.ShouldBe("sw-renamed");
        var readOnly = await client.SendAsync(writer, SnmpRequest.Set([new SnmpVarbind(SysDescr, SnmpValue.String("x"))]), ct);
        readOnly.ErrorStatus.ShouldBe(SnmpErrorStatus.NotWritable);
        readOnly.ErrorIndex.ShouldBe(1);
    }

    [Fact]
    public async Task SNMP_U_010_No_response_after_the_retries_is_a_timeout_failure()
    {
        await using var agent = new TestAgent { Silent = true };
        var clock = new TestClock();
        await using var client = new UdpSnmpClient(clock);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V2c, retries: 2, timeoutMs: 100), new OctetString("public"), null, null, null);

        var request = client.SendAsync(session, SnmpRequest.Get([SysDescr]), TestContext.Current.CancellationToken).AsTask();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await SnmpHarness.Eventually(() => agent.Requests == attempt);
            await ExpireAsync(clock, attempt, session.Agent.Timeout);
        }

        var failure = await Should.ThrowAsync<SnmpRequestException>(() => Within(request));
        failure.Failure.ShouldBe(SnmpFailure.Timeout);
        failure.Message.ShouldContain("after 3 attempts");
        agent.Requests.ShouldBe(3);
        client.Stats.Timeouts.ShouldBe(3);
    }

    [Fact]
    public async Task SNMP_U_023_A_lost_datagram_is_sent_again_after_the_timeout()
    {
        await using var agent = new TestAgent { DropNext = 1 };
        agent.Set(SysDescr, SnmpValue.String("Test switch"));
        var clock = new TestClock();
        await using var client = new UdpSnmpClient(clock);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V2c, retries: 1), new OctetString("public"), null, null, null);

        var response = client.SendAsync(session, SnmpRequest.Get([SysDescr]), TestContext.Current.CancellationToken).AsTask();
        await ExpireAsync(clock, attempt: 1, session.Agent.Timeout);

        (await Within(response)).Varbinds.ShouldHaveSingleItem().Value.Text.ShouldBe("Test switch");
        agent.Requests.ShouldBe(2);
        client.Stats.Timeouts.ShouldBe(1);
    }

    public static TheoryData<string> OddAnswers => new(_oddAnswers.Keys);

    private static readonly Dictionary<string, Func<byte[], byte[]>> _oddAnswers = new(StringComparer.Ordinal)
    {
        ["nothing"] = _ => [],
        ["garbage"] = _ => [0x30, 0x82, 0xff, 0xff, 1, 2, 3],
        ["cut off"] = request => request[..(request.Length / 2)],
        ["the request itself"] = request => request,
        ["another request id"] = _ => new ResponseMessage(1, VersionCode.V2, new OctetString("public"), ErrorCode.NoError, 0, []).ToBytes(),
        ["a v1 trap"] = _ => new TrapV1Message(VersionCode.V1, IPAddress.Loopback, new OctetString("public"), new ObjectIdentifier("1.3.6.1.4.1.9"),
            GenericCode.ColdStart, 0, 5, []).ToBytes(),
        ["a v2c trap"] = _ => new TrapV2Message(7, VersionCode.V2, new OctetString("public"), new ObjectIdentifier("1.3.6.1.6.3.1.1.5.1"), 5, []).ToBytes(),
        ["a v3 message"] = _ => new Discovery(1, 2, Messenger.MaxMessageSize).ToBytes(),
    };

    [Theory]
    [MemberData(nameof(OddAnswers))]
    public async Task SNMP_U_023_An_odd_answer_ends_in_the_timeout_and_the_client_goes_on_working(string answer)
    {
        await using var agent = new TestAgent { OddAnswer = _oddAnswers[answer] };
        agent.Set(SysDescr, SnmpValue.String("Test switch"));
        var clock = new TestClock();
        await using var client = new UdpSnmpClient(clock);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V2c, retries: 1), new OctetString("public"), null, null, null);
        var ct = TestContext.Current.CancellationToken;

        var request = client.SendAsync(session, SnmpRequest.Get([SysDescr]), ct).AsTask();
        await SnmpHarness.Eventually(() => agent.Requests == 1);
        await ExpireAsync(clock, attempt: 1, session.Agent.Timeout);
        await SnmpHarness.Eventually(() => agent.Requests == 2);
        await ExpireAsync(clock, attempt: 2, session.Agent.Timeout);

        (await Should.ThrowAsync<SnmpRequestException>(() => Within(request))).Failure.ShouldBe(SnmpFailure.Timeout);

        agent.OddAnswer = null;
        (await Within(client.SendAsync(session, SnmpRequest.Get([SysDescr]), ct).AsTask())).Varbinds.ShouldHaveSingleItem().Value.Text.ShouldBe("Test switch");
    }

    /// <summary>
    /// Lets the timeout of the <paramref name="attempt"/>-th datagram of a client elapse, once its timer is armed. Only for datagrams that
    /// are never answered: one answered before the client waits for it arms no timer.
    /// </summary>
    private static async Task ExpireAsync(TestClock clock, int attempt, TimeSpan timeout)
    {
        await clock.WaitForTimersAsync(attempt, TestContext.Current.CancellationToken).WaitAsync(TestTimeouts.Default, TimeProvider.System);
        clock.Advance(timeout);
    }

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(TestTimeouts.Default, TimeProvider.System, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("Sha1", "Aes128")]
    [InlineData("Sha224", "Aes128")]
    [InlineData("Sha256", "Aes128")]
    [InlineData("Sha256", "Aes192")]
    [InlineData("Sha384", "Aes256")]
    [InlineData("Sha512", "Aes256")]
    [InlineData("Sha256", "None")]
    [InlineData("Md5", "Des")]
    [InlineData("None", "None")]
    public async Task SNMP_U_011_V3_discovers_the_engine_and_talks_with_every_auth_and_priv_combination(string authName, string privName)
    {
        var auth = Enum.Parse<AuthProtocol>(authName);
        var priv = Enum.Parse<PrivProtocol>(privName);
        await using var agent = new TestAgent();
        agent.Set(SysDescr, SnmpValue.String("v3 agent"));
        agent.AddUser("monitor", AgentSessions.Privacy(auth, AuthKey, priv, PrivKey));
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V3), null, new OctetString("monitor"), null,
            AgentSessions.Privacy(auth, AuthKey, priv, PrivKey));
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(session, SnmpRequest.Get([SysDescr]), ct);

        response.Varbinds.ShouldHaveSingleItem().Value.Text.ShouldBe("v3 agent");
        session.EngineId.ShouldBe("80001F8880AABBCCDDEEFF0011");

        // The agent's clock jumps: the time-window report re-synchronises the session and the request is retried.
        agent.EngineTime += 5_000;
        (await client.SendAsync(session, SnmpRequest.Get([SysDescr]), ct)).Varbinds[0].Value.Text.ShouldBe("v3 agent");
        session.Report!.Parameters!.EngineTime!.ToInt32().ShouldBe(agent.EngineTime);
    }

    [Fact]
    public void SNMP_U_011_Key_localisation_matches_the_RFC_test_vectors()
    {
        var password = Encoding.ASCII.GetBytes("maplesyrup");
        var engineId = Convert.FromHexString("000000000000000000000002");

        // RFC 3414 A.3.1 and A.3.2.
#pragma warning disable CS0618 // legacy protocols, still supported
        Convert.ToHexString(new MD5AuthenticationProvider(new OctetString("maplesyrup")).PasswordToKey(password, engineId))
            .ShouldBe("526F5EED9FCCE26F8964C2930787D82B");
        Convert.ToHexString(new SHA1AuthenticationProvider(new OctetString("maplesyrup")).PasswordToKey(password, engineId))
            .ShouldBe("6695FEBC9288E36282235FC7151F128497B38F3F");
#pragma warning restore CS0618

        // FIPS 180-4 SHA-224 and RFC 4231 HMAC-SHA-224 known answers (the SHA-224 used for usmHMAC128SHA224AuthProtocol).
        Convert.ToHexString(Sha224.Hash("abc"u8)).ShouldBe("23097D223405D8228642A477BDA255B32AADBCE4BDA0B3F7E36C9DA7");
        Convert.ToHexString(Sha224.Hash(Encoding.ASCII.GetBytes(new string('a', 1_000_000))))
            .ShouldBe("20794655980C91D8BBB4C1EA97618A4BF03F42581948B2EE4EE7AD67");
        Convert.ToHexString(Sha224AuthenticationProvider.Hmac(Enumerable.Repeat((byte)0x0b, 20).ToArray(), "Hi There"u8.ToArray()))
            .ShouldBe("896FB1128ABBDF196832107CD49DF33F47B4B1169912BA4F53684B22");

        // RFC 3414 A.2 localisation with SHA-224: Kul = H(Ku || engineID || Ku), Ku = H(1 MiB of the repeated password).
        var ku = Sha224.Hash(Enumerable.Range(0, 1_048_576).Select(i => password[i % password.Length]).ToArray());
        var expected = Sha224.Hash([.. ku, .. engineId, .. ku]);
        new Sha224AuthenticationProvider(new OctetString("maplesyrup")).PasswordToKey(password, engineId).ShouldBe(expected);
        new Sha224AuthenticationProvider(new OctetString("maplesyrup")).DigestLength.ShouldBe(16);
    }

    [Theory]
    [InlineData("5.0", "Wrong authentication key or protocol.")]
    [InlineData("6.0", "Wrong privacy key or protocol.")]
    [InlineData("1.0", "The agent does not support the requested security level (authentication or privacy).")]
    public async Task SNMP_U_012_V3_security_reports_become_plain_authentication_failures(string report, string message)
    {
        await using var agent = new TestAgent { ForcedReport = report };
        agent.AddUser("monitor", AgentSessions.Privacy(AuthProtocol.Sha256, AuthKey, PrivProtocol.Aes128, PrivKey));
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V3), null, new OctetString("monitor"), null,
            AgentSessions.Privacy(AuthProtocol.Sha256, AuthKey, PrivProtocol.Aes128, PrivKey));

        var failure = await Should.ThrowAsync<SnmpRequestException>(async () => await client.SendAsync(session, SnmpRequest.Get([SysDescr]), TestContext.Current.CancellationToken));

        failure.Failure.ShouldBe(SnmpFailure.Authentication);
        failure.Message.ShouldBe(message);
        Should.Throw<SnmpRequestException>(() => AgentSessions.Privacy(AuthProtocol.Sha256, null, PrivProtocol.None, null)).Failure.ShouldBe(SnmpFailure.Authentication);
    }

    [Fact]
    public async Task SNMP_U_012_V3_responses_with_a_wrong_digest_are_dropped()
    {
        // The agent knows the user with another authentication key: it decrypts the request and signs its response with its key.
        await using var agent = new TestAgent { IgnoreDigest = true };
        agent.Set(SysDescr, SnmpValue.String("forged"));
        agent.AddUser("monitor", AgentSessions.Privacy(AuthProtocol.Sha256, "anotherkey99", PrivProtocol.Aes128, PrivKey));
        var clock = new TestClock();
        await using var client = new UdpSnmpClient(clock);
        var session = new AgentSession(Agent(agent.Port, SnmpVersionCode.V3, retries: 0, timeoutMs: 300), null, new OctetString("monitor"), null,
            AgentSessions.Privacy(AuthProtocol.Sha256, AuthKey, PrivProtocol.Aes128, PrivKey));

        var request = client.SendAsync(session, SnmpRequest.Get([SysDescr]), TestContext.Current.CancellationToken).AsTask();
        await SnmpHarness.Eventually(() => client.Stats.Undecodable > 0);

        // The engine is discovered and the only answer dropped: nothing but the timeout is left, whenever its timer gets armed.
        while (!request.IsCompleted)
        {
            clock.Advance(session.Agent.Timeout);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        var failure = await Should.ThrowAsync<SnmpRequestException>(() => Within(request));
        failure.Failure.ShouldBe(SnmpFailure.Timeout, "a response failing the digest is not the agent's");
    }
}
