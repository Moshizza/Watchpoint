using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts.Push;

namespace Watchpoint.Notifications.Tests;

/// <summary>Stands in for the push relay (spec PSH §3): it knows the phones that it was told, and refuses what it is told to refuse.</summary>
internal sealed class FakePushRelay : HttpMessageHandler, IPushRelaySigner
{
    private int _tokens;

    /// <summary>Gets what was asked: path, sender, body.</summary>
    public List<(Uri Address, string Path, string Sender, JsonNode Body)> Asked { get; } = [];

    /// <summary>Gets the phones it knows: relay token → device token.</summary>
    public Dictionary<string, string> Phones { get; } = [];

    /// <summary>Gets or sets whether nobody reaches it.</summary>
    public bool Away { get; set; }

    /// <summary>Gets or sets the hosts that cannot be reached.</summary>
    public HashSet<string> Down { get; } = [];

    /// <summary>Gets or sets its refusal of everything, e.g. <c>relay.site.disabled</c>. A site that is switched off or whose licence was taken back may still remove phones.</summary>
    public (HttpStatusCode Status, string Code)? Refusal { get; set; }

    /// <summary>Gets or sets what becomes of a message, by the token of Apple or Google (default: sent).</summary>
    public Func<string, string> Becomes { get; set; } = _ => "sent";

    /// <summary>Gets the messages that it handed over, with the token of Apple or Google.</summary>
    public List<(string Device, JsonNode Message)> Sent { get; } = [];

    public string SiteId { get; set; } = "site-1";

    public string[] Endpoints { get; set; } = ["https://push.example.com", "http://push.example.com", "https://push2.example.com"];

    public int Count(string path) => Asked.Count(a => a.Path == path);

    public Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? site, ReadOnlyMemory<byte> body, CancellationToken ct) =>
        Task.FromResult(Result.Success<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["X-Wp-Site"] = site ?? "installation" }));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Away || Down.Contains(request.RequestUri!.Host))
        {
            throw new HttpRequestException("away");
        }

        var path = request.RequestUri.AbsolutePath;
        if (path == "/v1/health")
        {
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        Asked.Add((request.RequestUri, path, request.Headers.GetValues("X-Wp-Site").Single(), body));
        if (Refusal is { } refusal && !(path == "/v1/tokens/remove" && refusal.Status == HttpStatusCode.Forbidden))
        {
            return Answer(refusal.Status, new JsonObject { ["code"] = refusal.Code });
        }

        switch (path)
        {
            case "/v1/sites/register":
                return Answer(HttpStatusCode.OK, new JsonObject { ["siteId"] = SiteId, ["endpoints"] = JsonSerializer.SerializeToNode(Endpoints) });
            case "/v1/tokens":
                var device = body["deviceToken"]!.GetValue<string>();
                foreach (var old in Phones.Where(p => p.Value == device).Select(p => p.Key).ToList())
                {
                    Phones.Remove(old);
                }

                var token = "relay-" + ++_tokens;
                Phones[token] = device;
                return Answer(HttpStatusCode.OK, new JsonObject { ["relayToken"] = token });
            case "/v1/tokens/renew":
                return Answer(HttpStatusCode.OK, new JsonObject { ["unknown"] = JsonSerializer.SerializeToNode(Tokens().Where(t => !Phones.ContainsKey(t))) });
            case "/v1/push":
                var results = new JsonArray();
                foreach (var message in body["messages"]!.AsArray())
                {
                    var known = Phones.GetValueOrDefault(message!["relayToken"]!.GetValue<string>());
                    var result = known is null ? "unknownToken" : Becomes(known);
                    if (result == "sent")
                    {
                        Sent.Add((known!, message));
                    }
                    else if (result == "invalidToken")
                    {
                        Phones.Remove(message["relayToken"]!.GetValue<string>());
                    }

                    results.Add((JsonNode)new JsonObject { ["result"] = result, ["reason"] = result == "sent" ? null : "apns.test" });
                }

                return Answer(HttpStatusCode.OK, new JsonObject { ["results"] = results });
            case "/v1/tokens/remove":
                Tokens().ForEach(t => Phones.Remove(t));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        List<string> Tokens() => [.. body["relayTokens"]!.AsArray().Select(t => t!.GetValue<string>())];
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, JsonObject body) => new(status) { Content = new StringContent(body.ToJsonString()) };
}
