using System.Text.Json;

namespace Watchpoint.Licensing.Format.Tests;

/// <summary>Test fixtures signed with the embedded release key's matching private key (a repository fixture, not a real secret).</summary>
internal static class LicenceFixtures
{
    /// <summary>The private key matching <see cref="EmbeddedKeys.ReleaseKeys"/>'s <c>lic-2026-1</c>.</summary>
    public static readonly byte[] ReleasePrivateKey = Convert.FromBase64String("0BqVSr6cEmbZ6rF4IDAXHdHYJCEfsyYIX3GcJg+HlrU=");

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

    /// <summary>Builds a full <c>.wplic</c> document, signed with <see cref="ReleasePrivateKey"/> (or a given raw private key).</summary>
    /// <param name="payloadJson">The payload JSON (see <see cref="PayloadJson"/>).</param>
    /// <param name="keyId">The <c>signature.keyId</c>.</param>
    /// <param name="privateKey">The signing key; defaults to <see cref="ReleasePrivateKey"/>.</param>
    /// <param name="formatVersion">The <c>format</c> major version.</param>
    public static string SignedDocument(string payloadJson, string keyId = "lic-2026-1", byte[]? privateKey = null, int formatVersion = 1)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var canonical = CanonicalJson.CanonicalizeToUtf8(document.RootElement);
        var signature = Signatures.Sign(canonical, privateKey ?? ReleasePrivateKey);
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
