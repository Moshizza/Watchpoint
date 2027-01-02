using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Tests.Internal.Portal;

/// <summary>The portal as the tests need it: what it was sent, and what it answers.</summary>
internal sealed class FakePortal : HttpMessageHandler
{
    public static readonly Uri Address = new("https://portal.test/");

    private const string AnswerKeyId = "answer-test";

    private static readonly (byte[] PublicKey, byte[] PrivateKey) _answers = Signatures.NewKeyPair();

    /// <summary>The key of this portal's answers, beside another one as during the change of a key.</summary>
    public static TrustedKeys AnswerKeys { get; } = new([new EmbeddedKey("answer-before", Signatures.NewKeyPair().PublicKey, null, null), new EmbeddedKey(AnswerKeyId, _answers.PublicKey, null, null)], forLicences: false);

    /// <summary>The signed answer to a check-in, as the real portal gives it.</summary>
    /// <param name="body">What was asked.</param>
    /// <param name="change">What the portal says, or what is wrong with the answer.</param>
    /// <param name="keyId">The id of the key it names.</param>
    /// <param name="key">The key it signs with.</param>
    /// <returns>The text.</returns>
    public static string AnswerTo(string body, Func<CheckInAnswer, CheckInAnswer>? change = null, string keyId = AnswerKeyId, byte[]? key = null)
    {
        var asked = JsonNode.Parse(body)!;
        var answer = new CheckInAnswer((string)asked["installationId"]!, (string)asked["licenceId"]!, (int)asked["version"]!, (string)asked["sentAt"]!, (string)asked["nonce"]!, null, false, false);
        return CheckInAnswerDocument.Sign(change is null ? answer : change(answer), keyId, key ?? _answers.PrivateKey);
    }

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
