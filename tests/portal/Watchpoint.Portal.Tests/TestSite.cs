using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Sites;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>A site that asks for a licence and checks in, with the code that signs in the product.</summary>
internal sealed class TestSite(PortalHarness portal) : IDisposable
{
    public static readonly RequestUsage Usage = new(12.5m, 2, 1, 0, 1, 0, ["int.salto"]);

    public string InstallationId { get; init; } = Guid.NewGuid().ToString();

    public (byte[] PublicKey, byte[] PrivateKey) Key { get; init; } = Signatures.NewKeyPair();

    /// <summary>What the hashes of the hardware are made from.</summary>
    public string Hardware { get; init; } = Guid.NewGuid().ToString();

    /// <summary>The site's program: no cookie, no antiforgery token.</summary>
    public Browser Http { get; init; } = portal.Browser();

    public LicenceRequestDocument Request(string? code, RequestKind kind = RequestKind.Activation) => new(
        LicenceRequestFile.DocumentFormat, Guid.CreateVersion7(), kind, code, null, new RequestSite("Head office", InstallationId, "Africa/Casablanca", "MA"),
        [new NodeFootprint("node-1", Footprint.Create(FootprintComponent.All.ToDictionary(k => k, k => FootprintComponent.NormalizeAndHash(k, Hardware))))],
        Usage, "1.4.0", portal.Time.GetUtcNow(), "Please hurry\nThank you");

    public string File(LicenceRequestDocument request) => Sign(LicenceRequestFile.Canonical(request));

    public string Sign(string document) => LicenceRequestFile.Write(document, Key.PublicKey, Key.PrivateKey);

    public async Task<(HttpStatusCode Status, string? Code)> SendAsync(string file)
    {
        using var response = await Http.SendAsync(HttpMethod.Post, "requests", file, csrf: false);
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(PortalHarness.Ct)).RootElement;
        return (response.StatusCode, response.IsSuccessStatusCode ? answer.GetProperty("status").GetString() : answer.GetProperty("code").GetString());
    }

    public Task<(HttpStatusCode Status, string? Code)> SendAsync(LicenceRequestDocument request) => SendAsync(File(request));

    public Task<JsonElement> AnswerAsync(Guid id) => Http.JsonAsync(HttpMethod.Get, $"requests/{id}");

    public JsonObject CheckIn(string licence, int version = 1, TimeSpan clock = default) => new()
    {
        ["installationId"] = InstallationId,
        ["licenceId"] = licence,
        ["version"] = version,
        ["sentAt"] = (portal.Time.GetUtcNow() + clock).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["nonce"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        ["usage"] = JsonSerializer.SerializeToNode(Usage, JsonSerializerOptions.Web),
    };

    public string Sign(JsonObject checkIn) => LicenceRequestFile.SignCheckIn(JsonSerializer.SerializeToElement(checkIn), Key.PublicKey, Key.PrivateKey);

    public async Task<(HttpStatusCode Status, JsonElement Answer)> CheckInAsync(string body)
    {
        using var response = await Http.SendAsync(HttpMethod.Post, "checkin", body, csrf: false);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(PortalHarness.Ct)).RootElement);
    }

    /// <summary><c>ok</c>, or the code of the refusal.</summary>
    public async Task<string?> CheckedInAsync(string licence, int version = 1, TimeSpan clock = default)
    {
        var (status, answer) = await CheckInAsync(Sign(CheckIn(licence, version, clock)));
        return status == HttpStatusCode.OK ? "ok" : answer.GetProperty("code").GetString();
    }

    public void Dispose() => Http.Dispose();
}

internal static class SiteSetup
{
    /// <summary>An order of the customer with a code for each site.</summary>
    public static Task<List<string>> OrderAsync(this PortalHarness portal, Organisation customer, int sites = 1, bool cancelled = false) => portal.WithDbAsync(async db =>
    {
        var codes = Enumerable.Range(0, sites).Select(_ => ActivationCode.Create()).ToList();
        db.Orders.Add(new Order
        {
            Id = Guid.CreateVersion7(),
            Number = Guid.NewGuid().ToString("N"),
            CustomerId = customer.Id,
            Model = LicenceModelKind.Perpetual,
            Until = new DateOnly(2030, 1, 1),
            CreatedAt = portal.Time.GetUtcNow(),
            CancelledAt = cancelled ? portal.Time.GetUtcNow() : null,
            Sites = [.. codes.Select((code, i) => new OrderSite { Id = Guid.CreateVersion7(), Number = i + 1, CodeHash = ActivationCode.Hash(ActivationCode.Normalize(code)!), CodeEnding = code[^5..] })],
        });
        await db.SaveChangesAsync(PortalHarness.Ct);
        return codes;
    });

    /// <summary>A site whose first request was accepted, and the id of that request.</summary>
    public static async Task<(TestSite Site, Guid RequestId)> KnownSiteAsync(this PortalHarness portal, Organisation customer)
    {
        var site = new TestSite(portal);
        var request = site.Request((await portal.OrderAsync(customer))[0]);
        Assert.Equal(HttpStatusCode.OK, (await site.SendAsync(request)).Status);
        return (site, request.RequestId);
    }

    /// <summary>What the signer will do: the licence is only a text here.</summary>
    public static Task<int> IssueAsync(this PortalHarness portal, TestSite site, Guid request, string licence, int version = 1, DateOnly? until = null, LicenceModelKind model = LicenceModelKind.Perpetual, string edition = "professional") => portal.WithDbAsync(async db =>
    {
        if (await db.Licences.AnyAsync(l => l.RequestId == request, PortalHarness.Ct))
        {
            // A request has one licence, so the next one belongs to another request.
            var again = site.Request(null, RequestKind.Renewal);
            Assert.Equal(HttpStatusCode.OK, (await site.SendAsync(again)).Status);
            request = again.RequestId;
        }

        db.Licences.Add(new IssuedLicence { LicenceId = licence, Version = version, InstallationId = site.InstallationId, RequestId = request, Edition = edition, Model = model, Until = until ?? new DateOnly(2030, 1, 1), Document = $"{licence} v{version}", IssuedAt = portal.Time.GetUtcNow() });
        return await db.SaveChangesAsync(PortalHarness.Ct);
    });

    public static Task<List<string>> FlagsAsync(this PortalHarness portal, TestSite site) => portal.WithDbAsync(db =>
        db.Flags.Where(f => f.InstallationId == site.InstallationId).OrderBy(f => f.Id).Select(f => f.Kind + " " + f.Details).ToListAsync(PortalHarness.Ct));
}
