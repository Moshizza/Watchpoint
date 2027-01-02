using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class EmbeddedKeysTests
{
    private static readonly string[] _sourceFolders = ["src", "tests", "tools"];

    [Fact]
    public void LIC_U_003_Dev_keys_disabled_without_the_build_flag()
    {
        // This test assembly is built without WATCHPOINT_DEV_KEYS, so the marker attribute must be absent
        // from Watchpoint.Licensing.Format, and the dev key must not be trusted.
        typeof(EmbeddedKeys).Assembly.GetCustomAttribute<DevKeysEnabledAttribute>().ShouldBeNull();
        EmbeddedKeys.AreDevKeysEnabled.ShouldBeFalse();
        TrustedKeys.Embedded.Find(EmbeddedKeys.DevKeyId, DateTimeOffset.UtcNow).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_003_Attribute_is_assembly_scoped_so_CI_can_check_release_builds()
    {
        typeof(DevKeysEnabledAttribute).GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn.ShouldBe(AttributeTargets.Assembly);
    }

    [Fact]
    public void LIC_U_002_A_key_is_valid_at_or_after_its_NotBefore()
    {
        LicenceFixtures.Trusted.Find(LicenceFixtures.KeyId, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)).ShouldNotBeNull();
        LicenceFixtures.Trusted.Find(LicenceFixtures.KeyId, new DateTimeOffset(2025, 12, 31, 23, 59, 59, TimeSpan.Zero)).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_002_Unknown_key_id_returns_null()
    {
        LicenceFixtures.Trusted.Find("unknown", DateTimeOffset.UtcNow).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_092_A_retired_key_id_is_refused_even_when_a_key_is_given_under_it()
    {
        var keys = new TrustedKeys([new EmbeddedKey("lic-2026-1", LicenceFixtures.PublicKeyOf(LicenceFixtures.PrivateKey), null, null)]);
        var json = LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(), keyId: "lic-2026-1");

        var result = LicenceDocument.Parse(json, keys);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.UnknownKey);
    }

    [Fact]
    public void LIC_U_093_Without_a_release_key_a_licence_is_refused_with_that_reason()
    {
        EmbeddedKeys.ReleaseKeys.ShouldNotContain(k => EmbeddedKeys.RetiredKeyIds.Contains(k.KeyId));
        var result = LicenceDocument.Parse(LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson()), new TrustedKeys([]));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicenceFormatErrors.NoReleaseKey);
    }

    [Fact]
    public void LIC_U_094_No_private_key_of_a_trusted_key_is_in_the_sources()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Directory.Packages.props")))
        {
            root = root.Parent!;
        }

        var trusted = EmbeddedKeys.ReleaseKeys.Select(k => Convert.ToBase64String(k.PublicKey))
            .Append(Convert.ToBase64String(TrustedDevelopmentPublicKey()))
            .ToHashSet(StringComparer.Ordinal);
        var found = _sourceFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root.FullName, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules"))
            .Where(file => Regex.Matches(File.ReadAllText(file), "\"([A-Za-z0-9+/]{43}=)\"")
                .Any(m => trusted.Contains(Convert.ToBase64String(LicenceFixtures.PublicKeyOf(Convert.FromBase64String(m.Groups[1].Value))))))
            .ToList();

        found.ShouldBeEmpty();
    }

    // The development key is not reachable through the set in a build without the flag, so it is read from the field.
    private static byte[] TrustedDevelopmentPublicKey() =>
        ((EmbeddedKey)typeof(EmbeddedKeys).GetField("_devKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).PublicKey;

    [Fact]
    public void LIC_U_313_The_keys_of_licences_and_of_the_portals_answers_are_never_the_same()
    {
        var licences = EmbeddedKeys.ReleaseKeys;
        var answers = EmbeddedKeys.AnswerKeys;
        licences.Select(k => k.KeyId).Intersect(answers.Select(k => k.KeyId)).ShouldBeEmpty();
        licences.Select(k => Convert.ToBase64String(k.PublicKey)).Intersect(answers.Select(k => Convert.ToBase64String(k.PublicKey))).ShouldBeEmpty();
        (licences.Count > 0 && answers.Count == 0).ShouldBeFalse("a release for licences has a key for the answers of the portal too: see the list for a release in spec LIC §4");

        // Where a list does not hold a key, its signature is worth nothing: an answer as a licence, and a licence as an answer.
        var other = new TrustedKeys([new EmbeddedKey("answer-1", LicenceFixtures.PublicKeyOf(RandomNumberGenerator.GetBytes(32)), null, null)], forLicences: false);
        var key = RandomNumberGenerator.GetBytes(32);
        LicenceDocument.Parse(LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson(), keyId: "answer-1", privateKey: key), LicenceFixtures.Trusted).IsSuccess.ShouldBeFalse();
        CheckInAnswerDocument.Verify(LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson()), other).IsSuccess.ShouldBeFalse();
        CheckInAnswerDocument.Verify(LicenceFixtures.SignedDocument(LicenceFixtures.PayloadJson()), LicenceFixtures.Trusted).IsSuccess.ShouldBeFalse("a licence is no answer, whatever key it has");
    }

    [Theory]
    [InlineData(CheckInAnswerDocument.Format, true)]
    [InlineData("watchpoint-check-in-answer/2", false)]
    [InlineData("watchpoint-other/1", false)]
    public void LIC_U_314_A_text_of_another_format_is_no_answer_even_with_a_good_signature(string format, bool good)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var keys = new TrustedKeys([new EmbeddedKey("answer-1", Signatures.PublicKeyOf(key), null, null)], forLicences: false);
        var body = JsonNode.Parse(CheckInAnswerDocument.Sign(new CheckInAnswer("i", "L-1", 1, "2027-01-02T10:00:00Z", "n", null, false, false), "answer-1", key))!.AsObject();
        body["format"] = format;
        body.Remove("signature");
        body["signature"] = Convert.ToBase64String(Signatures.Sign(CanonicalJson.CanonicalizeToUtf8(JsonSerializer.SerializeToElement(body)), key));

        CheckInAnswerDocument.Verify(body.ToJsonString(), keys).IsSuccess.ShouldBe(good);
    }
}
