using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>Builds and inserts signed <c>.wplic</c> documents into a test <see cref="LicensingDbContext"/>.</summary>
internal static class LicenceDbFixtures
{
    /// <summary>The private key matching <see cref="EmbeddedKeys.ReleaseKeys"/>'s <c>lic-2026-1</c> (a repository fixture, not a real secret).</summary>
    public static readonly byte[] ReleasePrivateKey = Convert.FromBase64String("0BqVSr6cEmbZ6rF4IDAXHdHYJCEfsyYIX3GcJg+HlrU=");

    public static string PayloadJson(
        string licenceId = "LIC-2026-000123",
        string issuedAt = "2026-11-03T10:00:00Z",
        string type = "hardwareBound",
        string installationId = "install-1",
        string nodesJson = """[{"nodeId":"node-1","footprint":{"v":1,"components":{"board":"aaaa","cpu":"bbbb","os":"cccc","disk":"dddd","nic":"eeee"}}}]""",
        string modelJson = """{"kind":"perpetual"}""",
        string edition = "professional",
        string quotasJson = "{}",
        string featuresJson = "[]") => $$"""
        {
          "licenceId": "{{licenceId}}", "version": 1, "issuedAt": "{{issuedAt}}",
          "customer": { "id": "C-1", "name": "Customer" },
          "site": { "name": "Site", "installationId": "{{installationId}}" },
          "type": "{{type}}",
          "nodes": {{nodesJson}},
          "model": {{modelJson}},
          "edition": "{{edition}}",
          "quotas": {{quotasJson}},
          "features": {{featuresJson}},
          "constraints": {}
        }
        """;

    public static string SignedDocument(string payloadJson, string keyId = "lic-2026-1", byte[]? privateKey = null)
    {
        using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
        var canonical = CanonicalJson.CanonicalizeToUtf8(document.RootElement);
        var signature = Signatures.Sign(canonical, privateKey ?? ReleasePrivateKey);
        return $$"""
            {
              "format": "watchpoint-licence/1",
              "payload": {{payloadJson}},
              "signature": { "alg": "Ed25519", "keyId": "{{keyId}}", "value": "{{Convert.ToBase64String(signature)}}" }
            }
            """;
    }

    public static async Task InsertCurrentAsync(Microsoft.EntityFrameworkCore.IDbContextFactory<LicensingDbContext> dbFactory, string document, string licenceId = "LIC-2026-000123")
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.Licences.Add(new LicenceRecord { Id = Guid.CreateVersion7(), LicenceId = licenceId, Version = 1, Document = document, ImportedAt = DateTimeOffset.UtcNow, Current = true });
        await db.SaveChangesAsync();
    }
}
