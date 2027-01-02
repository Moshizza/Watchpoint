using System.Runtime.InteropServices;
using System.Text;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;
using Net.Pkcs11Interop.Common;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Signer;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>The signer alone (spec LPT §7): its policy, its file, its keys and who may ask it.</summary>
public sealed partial class SignerTests
{
    private static readonly DateTimeOffset _now = new(2027, 3, 1, 10, 0, 0, TimeSpan.Zero);

    internal static LicencePayload Good { get; } = new(
        "LIC-2027-000000123", 1, _now, new CustomerInfo("C-1", "Bank"), new PartnerInfo("P-1", "Integrator"), new SiteInfo("Head office", "site-1"), LicenceType.HardwareBound,
        [new NodeFootprint("node-1", Footprint.Create(FootprintComponent.All.ToDictionary(k => k, k => FootprintComponent.NormalizeAndHash(k, "x"))))],
        new LicenceModel(LicenceModelKind.Perpetual, new DateOnly(2037, 3, 1)), "professional", new LicenceQuotas(500, 8, 5, 10, 2, 5), ["int.salto"], new LicenceConstraints(null, ["FR", "MA"]));

    [Fact]
    public void LPT_U_043_The_policy_signs_a_whole_licence_and_nothing_else()
    {
        string? Refused(LicencePayload payload) => SigningPolicy.Check(LicenceFile.Canonical(payload), _now).Refused;
        Refused(Good).ShouldBeNull();
        Refused(Good with { Replaces = ["LIC-2026-000777", "LIC-2026-000778"] }).ShouldBeNull();
        Refused(Good with { Partner = null, Constraints = new LicenceConstraints() }).ShouldBeNull();
        Refused(Good with { IssuedAt = _now.AddMinutes(5) }).ShouldBeNull();
        var few = new Footprint(1, new Dictionary<string, string?> { ["board"] = "a", ["cpu"] = "b", ["os"] = null });
        Refused(Good with { Type = LicenceType.OnlineValidated, Nodes = [new NodeFootprint("n", few)] }).ShouldBeNull();

        foreach (var (payload, field) in new (LicencePayload, string)[]
        {
            (Good with { LicenceId = "LIC-1" }, "licenceId"), (Good with { LicenceId = Good.LicenceId + "\n" }, "licenceId"), (Good with { Version = 0 }, "version"),
            (Good with { IssuedAt = _now.AddMinutes(6) }, "issuedAt"), (Good with { Customer = new("C-1", " ") }, "customer"), (Good with { Partner = new("", "x") }, "partner"),
            (Good with { Site = new("x", "") }, "site"), (Good with { Nodes = [] }, "nodes"), (Good with { Nodes = [new("n", few)] }, "nodes"),
            (Good with { Nodes = [new("n", Good.Nodes[0].Footprint with { V = 2 })] }, "nodes"), (Good with { Edition = "gold" }, "edition"),
            (Good with { Quotas = Good.Quotas with { DeviceUnits = -1 } }, "quotas"), (Good with { Quotas = Good.Quotas with { Nodes = null } }, "quotas"),
            (Good with { Replaces = ["LIC-1"] }, "replaces"), (Good with { Replaces = [Good.LicenceId] }, "replaces"), (Good with { Replaces = [] }, "replaces"),
            (Good with { Replaces = ["LIC-2026-000777", "LIC-2026-000777"] }, "replaces"), (Good with { Features = ["a", "a"] }, "features"), (Good with { Features = [""] }, "features"), (Good with { Constraints = new(null, []) }, "constraints"),
        })
        {
            Refused(payload).ShouldBe(field);
        }

        foreach (var (model, good) in new (LicenceModel, bool)[]
        {
            (new(LicenceModelKind.Perpetual, new DateOnly(2037, 3, 2)), false), (new(LicenceModelKind.Perpetual), false), (new(LicenceModelKind.Perpetual, new DateOnly(2020, 1, 1)), true),
            (new(LicenceModelKind.Perpetual, new DateOnly(2030, 1, 1), ExpiresAt: _now.AddDays(1)), false),
            (new(LicenceModelKind.Subscription, TermEnd: _now.AddYears(1)), true), (new(LicenceModelKind.Subscription, TermEnd: _now), false), (new(LicenceModelKind.Subscription, TermEnd: _now.AddYears(11)), false),
            (new(LicenceModelKind.Subscription, ExpiresAt: _now.AddYears(1)), false), (new(LicenceModelKind.Trial), false), (new(LicenceModelKind.Trial, ExpiresAt: _now.AddDays(30)), true),
            (new(LicenceModelKind.Developer, TermEnd: _now.AddDays(30)), false), (new(LicenceModelKind.Nfr, ExpiresAt: _now.AddDays(-1)), false),
        })
        {
            Refused(Good with { Model = model }).ShouldBe(good ? null : "model", model.ToString());
        }

        // Only the very text that the portal's writer makes: no other order, space, repeated or unknown field.
        var text = LicenceFile.Canonical(Good);
        LicenceFile.ReadPayload(text)!.LicenceId.ShouldBe(Good.LicenceId);
        foreach (var other in new[] { "", "{}", "[]", text + " ", text.Replace("{\"constraints\"", "{\"a\":1,\"constraints\"", StringComparison.Ordinal), text.Replace("{\"constraints\"", "{\"version\":2,\"constraints\"", StringComparison.Ordinal), text.Replace("\"version\":1", "\"version\":1.0", StringComparison.Ordinal) })
        {
            SigningPolicy.Check(other, _now).Refused.ShouldBe("format", other);
        }
    }

    [Fact]
    public async Task LPT_U_044_One_number_has_one_content_and_an_hour_has_a_limit_also_after_a_restart()
    {
        var time = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        var good = Good with { IssuedAt = new DateTimeOffset(time.GetUtcNow().Date, TimeSpan.Zero), Model = new(LicenceModelKind.Perpetual, new DateOnly(2030, 1, 1)) };
        var limit = new Dictionary<string, string?> { ["Signer:SignaturesPerHour"] = "4" };
        await using var signer = await SignerHarness.StartAsync(time, limit);
        async Task<StatusCode> AskAsync(LicencePayload payload, string key = SignerHarness.KeyId)
        {
            try
            {
                var text = LicenceFile.Canonical(payload);
                var signature = await signer.SignAsync(text, key);
                Signatures.Verify(Encoding.UTF8.GetBytes(text), signature, signer.Key.PublicKey).ShouldBeTrue();
                return StatusCode.OK;
            }
            catch (RpcException e)
            {
                return e.StatusCode;
            }
        }

        (await AskAsync(good)).ShouldBe(StatusCode.OK);
        (await AskAsync(good)).ShouldBe(StatusCode.OK, "the answer was lost and the portal asks again");
        (await AskAsync(good with { Edition = "enterprise" })).ShouldBe(StatusCode.AlreadyExists);
        (await AskAsync(good with { Version = 0 })).ShouldBe(StatusCode.InvalidArgument);
        (await AskAsync(good with { Version = 2 }, "other")).ShouldBe(StatusCode.NotFound);

        // A second signer on the same file does not start.
        Should.Throw<IOException>(() => new SignatureRecord(signer.SignatureFile));

        await signer.StopAsync();
        var before = await File.ReadAllTextAsync(signer.SignatureFile, PortalHarness.Ct);
        before.Split('\n').Length.ShouldBe(3);
        await File.AppendAllTextAsync(signer.SignatureFile, "{\"at\":\"20", PortalHarness.Ct); // the power went while a line was written
        await signer.StartAgainAsync(time, limit);
        (await AskAsync(good with { Edition = "enterprise" })).ShouldBe(StatusCode.AlreadyExists);
        (await AskAsync(good with { Version = 2 })).ShouldBe(StatusCode.OK);
        (await AskAsync(good with { Version = 3 })).ShouldBe(StatusCode.OK);
        (await AskAsync(good with { Version = 4 })).ShouldBe(StatusCode.ResourceExhausted);
        time.Advance(TimeSpan.FromMinutes(61));
        (await AskAsync(good with { Version = 4 })).ShouldBe(StatusCode.OK);
        await signer.StopAsync();
        (await File.ReadAllTextAsync(signer.SignatureFile, PortalHarness.Ct)).ShouldStartWith(before);

        // What was cut off is gone, and every line can be read.
        using (var record = new SignatureRecord(signer.SignatureFile))
        {
            record.HasOther(good.LicenceId, 4, "").ShouldBeTrue();
        }

        // A file that somebody changed stops the signer.
        await File.AppendAllTextAsync(signer.SignatureFile, "nothing\n", PortalHarness.Ct);
        Should.Throw<System.Text.Json.JsonException>(() => new SignatureRecord(signer.SignatureFile));
    }

    [Fact]
    public async Task LPT_U_045_Two_of_three_passphrases_open_a_key_file_but_not_in_production()
    {
        string[] three = ["first passphrase", "second passphrase", "third passphrase"];
        var (file, publicKey) = KeyFile.Create("lic-test-file", three);
        foreach (var two in new[] { three[..2], three[1..], [three[2], three[0]] })
        {
            var (keyId, key) = KeyFile.Open(file, two);
            keyId.ShouldBe("lic-test-file");
            Signatures.Verify([1, 2], Signatures.Sign([1, 2], key), publicKey).ShouldBeTrue();
        }

        foreach (var wrong in new string[][] { [], [three[0]], [three[0], three[0]], [three[0], "something else"] })
        {
            Should.Throw<InvalidDataException>(() => KeyFile.Open(file, wrong));
        }

        // The name is part of what is protected.
        Should.Throw<InvalidDataException>(() => KeyFile.Open(file.Replace("lic-test-file", "lic-other", StringComparison.Ordinal), three));
        Should.Throw<ArgumentException>(() => KeyFile.Create("k", [three[0], three[0], three[1]]));
        Should.Throw<ArgumentException>(() => KeyFile.Create("k", [three[0], three[1], "short"]));

        await using var signer = await SignerHarness.StartAsync();
        string[] settings =
        [
            $"--Signer:Certificate={signer.Pem("signer", "crt")}", $"--Signer:CertificateKey={signer.Pem("signer", "key")}", $"--Signer:Clients:0={signer.Fingerprint("portal")}",
            $"--Signer:SignatureFile={signer.SignatureFile}.other", "--Signer:KeyFile:Path=key.json",
        ];
        Should.Throw<InvalidOperationException>(() => SignerApp.Build([.. settings, "--environment=Production"])).Message.ShouldContain("production");
        Should.Throw<InvalidOperationException>(() => SignerApp.Build(settings)).Message.ShouldContain("production", customMessage: "nobody said what it is");
        Should.Throw<InvalidOperationException>(() => SignerApp.Build([.. settings, "--Signer:Pkcs11:Library=x", "--environment=Development"])).Message.ShouldContain("either");
        Should.Throw<InvalidOperationException>(() => SignerApp.Build(settings[..3])).Message.ShouldContain("Signer:SignatureFile");
    }

    [Fact]
    public void LPT_U_046_A_token_signs_and_a_key_that_can_leave_it_is_refused()
    {
        const string library = "/usr/lib/softhsm/libsofthsm2.so";
        if (!File.Exists(library))
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("WATCHPOINT_REQUIRE_CONTAINERS") == "1", "SoftHSM is not installed (package softhsm2).");
            Assert.Fail("SoftHSM is not installed (package softhsm2).");
        }

        var folder = Directory.CreateTempSubdirectory("wp-hsm-");
        try
        {
            var settings = Path.Combine(folder.FullName, "softhsm2.conf");
            File.WriteAllText(settings, $"directories.tokendir = {folder.FullName}\nlog.level = ERROR\n");
            SetNativeVariable("SOFTHSM2_CONF", settings, 1).ShouldBe(0); // .NET's own copy of the environment does not reach the library
            var publicKey = PrepareToken(library, ("lic-test-hsm", true, false), ("lic-test-copy", true, true), ("lic-test-open", false, true), ("lic-test-twice", true, false), ("lic-test-twice", true, false));

            var options = new Pkcs11Options { Library = library, TokenLabel = "watchpoint", Pin = "123456" };
            using var keys = new Pkcs11Keys(options);
            var data = Encoding.UTF8.GetBytes(LicenceFile.Canonical(Good));
            for (var i = 0; i < 3; i++)
            {
                Signatures.Verify(data, keys.Sign("lic-test-hsm", data)!, publicKey).ShouldBeTrue();
            }

            keys.Sign("lic-test-copy", data).ShouldNotBeNull("an encrypted copy in a second token is the backup");
            keys.Sign("lic-test-none", data).ShouldBeNull();
            Should.Throw<InvalidOperationException>(() => keys.Sign("lic-test-open", data)).Message.ShouldContain("read out");
            Should.Throw<InvalidOperationException>(() => keys.Sign("lic-test-twice", data)).Message.ShouldContain("more than once");
            options.TokenLabel = "another";
            Should.Throw<InvalidOperationException>(() => keys.Sign("lic-test-hsm", data)).Message.ShouldContain("0 tokens");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LPT_U_099_The_signer_answers_only_the_certificate_that_it_knows()
    {
        await using var signer = await SignerHarness.StartAsync();
        var payload = LicenceFile.Canonical(Good with { IssuedAt = TimeProvider.System.GetUtcNow().AddDays(-1), Model = new(LicenceModelKind.Perpetual, new DateOnly(2030, 1, 1)) });
        (await signer.SignAsync(payload)).Length.ShouldBe(64);
        foreach (var other in new[] { "stranger", "signer", null })
        {
            var refused = await Should.ThrowAsync<RpcException>(() => signer.SignAsync(payload, certificate: other));
            refused.StatusCode.ShouldBeOneOf(StatusCode.Unavailable, StatusCode.Internal);
        }

        await signer.StopAsync();
        (await File.ReadAllLinesAsync(signer.SignatureFile, PortalHarness.Ct)).Length.ShouldBe(1);
    }

    /// <summary>Makes a token with keys, as a person does with the maker's tool. Returns the public half of the first one.</summary>
    private static byte[] PrepareToken(string library, params (string Label, bool Sensitive, bool Extractable)[] keys)
    {
        const CKM EdwardsKeyPair = (CKM)0x1055;
        var factories = Pkcs11Keys.Factories;
        using var module = factories.Pkcs11LibraryFactory.LoadPkcs11Library(factories, library, AppType.MultiThreaded);
        module.GetSlotList(SlotsType.WithTokenPresent)[0].InitToken("so-123456", "watchpoint");
        var slot = module.GetSlotList(SlotsType.WithTokenPresent).Single(s => s.GetTokenInfo().Label.TrimEnd() == "watchpoint");
        using (var officer = slot.OpenSession(SessionType.ReadWrite))
        {
            officer.Login(CKU.CKU_SO, "so-123456");
            officer.InitPin("123456");
            officer.Logout();
        }

        using var session = slot.OpenSession(SessionType.ReadWrite);
        session.Login(CKU.CKU_USER, "123456");
        var make = factories.ObjectAttributeFactory;
        var points = new List<byte[]>();
        foreach (var (label, sensitive, extractable) in keys)
        {
            using var mechanism = factories.MechanismFactory.Create(EdwardsKeyPair);
            session.GenerateKeyPair(
                mechanism,
                [make.Create(CKA.CKA_TOKEN, true), make.Create(CKA.CKA_VERIFY, true), make.Create(CKA.CKA_LABEL, label), make.Create(CKA.CKA_EC_PARAMS, [0x13, 0x0c, .. "edwards25519"u8])],
                [make.Create(CKA.CKA_TOKEN, true), make.Create(CKA.CKA_PRIVATE, true), make.Create(CKA.CKA_SIGN, true), make.Create(CKA.CKA_LABEL, label), make.Create(CKA.CKA_SENSITIVE, sensitive), make.Create(CKA.CKA_EXTRACTABLE, extractable)],
                out var publicKey,
                out _);
            points.Add(session.GetAttributeValue(publicKey, [CKA.CKA_EC_POINT])[0].GetValueAsByteArray()[^32..]);
        }

        session.Logout();
        return points[0];
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetNativeVariable(string name, string value, int overwrite);
}
