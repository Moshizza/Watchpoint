using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using NSec.Cryptography;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Requests;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>Builds and inserts signed <c>.wplic</c> documents into a test <see cref="LicensingDbContext"/>.</summary>
internal static class LicenceDbFixtures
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

    /// <summary>The installation of the tests, which a licence names unless a test says otherwise.</summary>
    public static readonly Guid Site = Guid.CreateVersion7();

    private const string NodeOne = """[{"nodeId":"node-1","footprint":{"v":1,"components":{"board":"aaaa","cpu":"bbbb","os":"cccc","disk":"dddd","nic":"eeee"}}}]""";

    public static string PayloadJson(
        string licenceId = "LIC-2026-000123",
        string issuedAt = "2026-01-02T10:00:00Z",
        string type = "hardwareBound",
        string? installationId = null,
        string? nodesJson = null,
        string modelJson = """{"kind":"perpetual"}""",
        string edition = "professional",
        string quotasJson = "{}",
        string featuresJson = "[]",
        int version = 1,
        string[]? replaces = null) => $$"""
        {
          "licenceId": "{{licenceId}}", "version": {{version}}, "issuedAt": "{{issuedAt}}",
          "customer": { "id": "C-1", "name": "Customer" },
          "site": { "name": "Site", "installationId": "{{installationId ?? Site.ToString()}}" },
          "type": "{{type}}",
          "nodes": {{nodesJson ?? NodeOne}},
          "model": {{modelJson}},
          "edition": "{{edition}}",
          "quotas": {{quotasJson}},
          "features": {{featuresJson}},
          "constraints": {}{{(replaces is null ? "" : $",\"replaces\":{System.Text.Json.JsonSerializer.Serialize(replaces)}")}}
        }
        """;

    public static string SignedDocument(string payloadJson, string keyId = KeyId, byte[]? privateKey = null)
    {
        using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
        var canonical = CanonicalJson.CanonicalizeToUtf8(document.RootElement);
        var signature = Signatures.Sign(canonical, privateKey ?? PrivateKey);
        return $$"""
            {
              "format": "watchpoint-licence/1",
              "payload": {{payloadJson}},
              "signature": { "alg": "Ed25519", "keyId": "{{keyId}}", "value": "{{Convert.ToBase64String(signature)}}" }
            }
            """;
    }

    /// <summary>The records of a node with its files in <paramref name="folder"/>; nodes of one site share the vault.</summary>
    public static LicenceRecords Records(Microsoft.EntityFrameworkCore.IDbContextFactory<LicensingDbContext> database, string folder, TimeProvider time, FakeSecretVault? vault = null,
        FakeBootstrapStore? store = null, string node = "local", Guid site = default, IMachineRun? machine = null, Watchpoint.Audit.Contracts.IAuditSink? audit = null) =>
        new(database, new LicensingOptions { DataDirectory = folder, NodeId = node, SiteId = site }, new RecordKeys(vault ?? new FakeSecretVault(), store ?? new FakeBootstrapStore()),
            Trusted, time, NullLogger<LicenceRecords>.Instance, machine, audit);

    public static async Task InsertCurrentAsync(Microsoft.EntityFrameworkCore.IDbContextFactory<LicensingDbContext> dbFactory, string document, string licenceId = "LIC-2026-000123")
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.Licences.Add(new LicenceRecord { Id = Guid.CreateVersion7(), LicenceId = licenceId, Version = 1, Document = document, ImportedAt = DateTimeOffset.UtcNow, Current = true });
        await db.SaveChangesAsync();
    }
}
