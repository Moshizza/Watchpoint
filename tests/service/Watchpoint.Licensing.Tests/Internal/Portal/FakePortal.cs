using System.Net;
using System.Text;

namespace Watchpoint.Licensing.Tests.Internal.Portal;

/// <summary>The portal as the tests need it: what it was sent, and what it answers.</summary>
internal sealed class FakePortal : HttpMessageHandler
{
    public static readonly Uri Address = new("https://portal.test/");

    public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = [];

    /// <summary>The answer to a call, as status and body.</summary>
    public Func<HttpMethod, string, string, (HttpStatusCode Status, string Body)> Answer { get; set; } =
        (_, _, _) => (HttpStatusCode.ServiceUnavailable, "{}");

    /// <summary>Runs once while a call is under way, for what a user does meanwhile.</summary>
    public Func<Task>? Meanwhile { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        Calls.Add((request.Method, path, body));
        var (status, answer) = Answer(request.Method, path, body);
        if (Meanwhile is { } meanwhile)
        {
            Meanwhile = null;
            await meanwhile();
        }

        return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    }
}
