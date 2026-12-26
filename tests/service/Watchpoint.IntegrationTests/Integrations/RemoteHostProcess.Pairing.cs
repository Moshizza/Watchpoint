using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>Pairing with a node of these tests.</summary>
internal sealed partial class RemoteHostProcess
{
    /// <summary>Creates a pairing code through the API (<c>POST /api/v1/hosts/pairing-codes</c>).</summary>
    public static async Task<(string Code, Guid HostId)> CreateCodeAsync(ConnectionNode node, string name, CancellationToken ct)
    {
        using var http = node.Http();
        using var created = await http.PostAsJsonAsync("api/v1/hosts/pairing-codes", new { name }, ct);
        var text = await created.Content.ReadAsStringAsync(ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        var body = JsonNode.Parse(text)!;
        return (body["code"]!.GetValue<string>(), Guid.Parse(body["hostId"]!.GetValue<string>()));
    }

    /// <summary>Pairs a new data folder with a fresh code; returns the host id.</summary>
    public static async Task<(Guid HostId, string Data)> PairAsync(ConnectionNode node, string name, CancellationToken ct)
    {
        var (code, hostId) = await CreateCodeAsync(node, name, ct);
        var data = Path.Combine(node.Data, "remote-hosts", name);
        await PairAsync(code, node.HttpsAddress, node.Services.GetRequiredService<ISiteCertificateService>().GetCaFingerprintSha256(), data, ct);
        return (hostId, data);
    }
}
