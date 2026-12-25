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
}
