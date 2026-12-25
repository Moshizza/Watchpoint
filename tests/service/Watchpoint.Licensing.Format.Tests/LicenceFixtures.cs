using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;

namespace Watchpoint.Licensing.Format.Tests;

/// <summary>Test fixtures signed with a key made for the run.</summary>
internal static class LicenceFixtures
{
    /// <summary>The id of the test key.</summary>
    public const string KeyId = "lic-test-1";

    /// <summary>A signing key made for this run; nothing is kept.</summary>
    public static readonly byte[] PrivateKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>The set that trusts <see cref="PrivateKey"/>.</summary>
    public static readonly TrustedKeys Trusted = new([new EmbeddedKey(KeyId, PublicKeyOf(PrivateKey), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), NotAfter: null)]);

    public static byte[] PublicKeyOf(byte[] privateKey)
    {
        using var key = Key.Import(SignatureAlgorithm.Ed25519, privateKey, KeyBlobFormat.RawPrivateKey);
        return key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
    }

    /// <summary>A valid payload JSON object (as a string), with the given <c>issuedAt</c>.</summary>
    public static string PayloadJson(string licenceId = "LIC-2026-000123", string issuedAt = "2026-11-03T10:00:00Z", string extra = "") => $$"""
        {
          "licenceId": "{{licenceId}}", "version": 3, "issuedAt": "{{issuedAt}}",
          "customer": { "id": "C-0456", "name": "Example Bank" },
          "site": { "name": "Head office", "installationId": "0192abcd" },
          "type": "hardwareBound",
          "nodes": [ { "nodeId": "node-1", "footprint": { "v": 1, "components": { "board": "aaaa", "cpu": "bbbb", "os": "cccc", "disk": "dddd", "nic": "eeee" } } } ],
          "model": { "kind": "perpetual" },
          "edition": "professional",
          "quotas": { "deviceUnits": 500 },
          "features": ["int.salto"],
          "constraints": {}{{extra}}
        }
        """;

    /// <summary>Builds a full <c>.wplic</c> document, signed with <see cref="PrivateKey"/> (or a given raw private key).</summary>
    /// <param name="payloadJson">The payload JSON (see <see cref="PayloadJson"/>).</param>
    /// <param name="keyId">The <c>signature.keyId</c>.</param>
    /// <param name="privateKey">The signing key; defaults to <see cref="PrivateKey"/>.</param>
    /// <param name="formatVersion">The <c>format</c> major version.</param>
    public static string SignedDocument(string payloadJson, string keyId = KeyId, byte[]? privateKey = null, int formatVersion = 1)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var canonical = CanonicalJson.CanonicalizeToUtf8(document.RootElement);
        var signature = Signatures.Sign(canonical, privateKey ?? PrivateKey);
        var signatureBase64 = Convert.ToBase64String(signature);
        return $$"""
            {
              "format": "watchpoint-licence/{{formatVersion}}",
              "payload": {{payloadJson}},
              "signature": { "alg": "Ed25519", "keyId": "{{keyId}}", "value": "{{signatureBase64}}" }
            }
            """;
    }
}
