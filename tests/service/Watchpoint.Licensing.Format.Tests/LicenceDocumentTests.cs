using Shouldly;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class LicenceDocumentTests
{
    [Fact]
    public void LIC_U_002_Valid_signature_parses_successfully()
    {
        var json = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson());
        var result = LicenceDocument.Parse(json, LicenceFixtures.Trusted);
        result.ShouldBeSuccess();
        result.Value.Payload.LicenceId.ShouldBe("LIC-2026-000123");
    }

    [Fact]
    public void LIC_U_002_Tampered_payload_fails_signature_verification()
    {
        var signed = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson());
        var tampered = signed.Replace("LIC-2026-000123", "LIC-2026-999999", StringComparison.Ordinal);
        var result = LicenceDocument.Parse(tampered, LicenceFixtures.Trusted);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.InvalidSignature);
    }

    [Fact]
    public void LIC_U_002_Unknown_key_id_refused()
    {
        var json = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(), keyId: "lic-does-not-exist");
        var result = LicenceDocument.Parse(json, LicenceFixtures.Trusted);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.UnknownKey);
    }

    [Fact]
    public void LIC_U_002_Expired_key_id_refused()
    {
        // issuedAt before the release key's NotBefore (2026-01-01) makes the key invalid at that date.
        var json = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(issuedAt: "2025-06-01T00:00:00Z"));
        var result = LicenceDocument.Parse(json, LicenceFixtures.Trusted);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.UnknownKey);
    }

    [Fact]
    public void LIC_U_004_Unknown_payload_fields_are_ignored()
    {
        var payload = LicenceFixtures.PayloadJson(extra: ""","unknownField":{"nested":true}""");
        var json = LicenceFixtures.SignedDocument(payload);
        var result = LicenceDocument.Parse(json, LicenceFixtures.Trusted);
        result.ShouldBeSuccess();
    }

    [Fact]
    public void LIC_U_321_The_licences_that_one_replaces_are_read_and_written_and_a_licence_without_them_stays_as_it_was()
    {
        LicencePayload? Read(string extra) => LicenceDocument.Parse(LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(extra: extra)), LicenceFixtures.Trusted)
            .TryGetValue(out var document, out _) ? document.Payload : null;

        var with = Read(""","replaces":["LIC-2026-000001","LIC-2026-000002"]""")!;
        with.Replaces.ShouldBe(["LIC-2026-000001", "LIC-2026-000002"]);
        LicenceFile.ReadPayload(LicenceFile.Canonical(with))!.Replaces.ShouldBe(with.Replaces);

        var without = Read("")!;
        without.Replaces.ShouldBeNull();
        LicenceFile.Canonical(without).ShouldNotContain("replaces");
        Read(""","replaces":"LIC-2026-000001" """).ShouldBeNull();
        Read(""","replaces":[null]""").ShouldBeNull();
    }

    [Fact]
    public void LIC_U_232_The_key_of_a_chip_is_read_and_written_and_a_licence_without_one_stays_as_it_was()
    {
        var key = NodeFootprint.ChipKeyOf([1, 2, 3]);

        var with = Payload(key);
        var without = Payload(null);

        with.Nodes.Single().ChipKey.ShouldBe(key);
        without.Nodes.Single().ChipKey.ShouldBeNull();
        LicenceFile.ReadPayload(LicenceFile.Canonical(with))!.Nodes.Single().ChipKey.ShouldBe(key);
        LicenceFile.Canonical(with).ShouldContain($"\"chipKey\":\"{key}\"");
        LicenceFile.Canonical(without).ShouldNotContain("chipKey");
    }

    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void LIC_U_232_A_licence_whose_key_is_no_name_of_a_key_is_refused(string key)
    {
        var json = LicenceFixtures.PayloadJson().Replace("\"nodeId\": \"node-1\"", $"\"nodeId\": \"node-1\", \"chipKey\": \"{key}\"", StringComparison.Ordinal);

        var refused = LicenceDocument.Parse(LicenceFixtures.SignedDocument(json), LicenceFixtures.Trusted);

        refused.Error.Args!["reason"].ShouldBe("malformed_payload");
    }

    private static LicencePayload Payload(string? key)
    {
        var json = LicenceFixtures.PayloadJson();
        json = key is null ? json : json.Replace("\"nodeId\": \"node-1\"", $"\"nodeId\": \"node-1\", \"chipKey\": \"{key}\"", StringComparison.Ordinal);
        return LicenceDocument.Parse(LicenceFixtures.SignedDocument(json), LicenceFixtures.Trusted).Value.Payload;
    }

    [Fact]
    public void LIC_U_004_Unsupported_format_major_version_refused()
    {
        var json = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(), formatVersion: 2);
        var result = LicenceDocument.Parse(json, LicenceFixtures.Trusted);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.FormatUnsupported);
    }

    [Fact]
    public void LIC_U_004_Missing_format_field_refused()
    {
        var result = LicenceDocument.Parse("""{"payload":{},"signature":{}}""", LicenceFixtures.Trusted);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.FormatUnsupported);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("{\"format\":\"watchpoint-licence/1\",\"payload\":{},\"signature\":{\"alg\":1,\"keyId\":2,\"value\":3}}")]
    [InlineData("{\"format\":\"watchpoint-licence/1\",\"format\":\"watchpoint-licence/1\",\"payload\":{},\"signature\":{}}")]
    [InlineData("{\"format\":\"watchpoint-licence/1\",\"payload\":{\"n\":1e400},\"signature\":{\"alg\":\"Ed25519\",\"keyId\":\"lic-test-1\",\"value\":\"AA==\"}}")]
    public void LIC_U_096_Any_other_content_is_refused_without_an_exception(string content)
    {
        var result = LicenceDocument.Parse(content, LicenceFixtures.Trusted);

        result.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void LIC_U_097_A_file_above_the_size_limit_is_refused_before_it_is_parsed()
    {
        var result = LicenceDocument.Parse(new string(' ', LicenceDocument.MaxLength + 1), LicenceFixtures.Trusted);

        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.TooLarge);
    }

    [Fact]
    public void LIC_U_098_Nothing_of_the_payload_is_read_before_its_signature_verified()
    {
        // A payload that cannot be read, not signed by anyone we trust: the answer is about the signature, not about the payload.
        var content = """{"format":"watchpoint-licence/1","payload":{"nodes":7},"signature":{"alg":"Ed25519","keyId":"lic-test-1","value":"AAAA"}}""";

        var result = LicenceDocument.Parse(content, LicenceFixtures.Trusted);

        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.InvalidSignature);
        result.Error.Args["reason"].ShouldBe("mismatch");
    }
}
