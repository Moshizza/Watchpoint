using System.Text;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Requests;

namespace Watchpoint.Portal.Web;

/// <summary>Marks an endpoint for sites: signatures count there and cookies do not, so it needs no antiforgery token.</summary>
internal sealed class ForSites;

internal sealed record TimeView(DateTimeOffset Time);

internal static class SiteEndpoints
{
    /// <summary>The rate limit of new requests: they are rare, and each one is work for a person.</summary>
    public const string RequestLimit = "requests";

    private const string FileType = "application/octet-stream";
    private const int LongestCheckIn = 16 * 1024;

    public static void MapSites(this IEndpointRouteBuilder routes)
    {
        var sites = routes.MapGroup("/api/v1").AllowAnonymous().WithMetadata(new ForSites());
        sites.MapPost("requests", async (HttpRequest request, RequestIntake intake, CancellationToken ct) =>
            (await request.ReadTextAsync(LicenceRequestFile.MaxLength, ct) is { } file ? await intake.SubmitAsync(file, null, ct) : Problems.RequestInvalid).ToResult())
            .RequireRateLimiting(RequestLimit);
        sites.MapGet("requests/{id:guid}", async (Guid id, RequestIntake intake, CancellationToken ct) => (await intake.AnswerAsync(id, ct)).ToResult());
        sites.MapPost("checkin", async (HttpRequest request, CheckInService checkIns, CancellationToken ct) =>
            (await request.ReadTextAsync(LongestCheckIn, ct) is { } body
                ? await checkIns.CheckInAsync(body, request.HttpContext.Connection.RemoteIpAddress?.ToString(), ct)
                : Problems.CheckInInvalid).ToResult(answer => Results.Text(answer, "application/json")));
        sites.MapGet("time", (TimeProvider time) => new TimeView(time.GetUtcNow()));

        routes.MapPost("/api/v1/requests/upload", async (HttpRequest request, Actor actor, RequestIntake intake, CancellationToken ct) =>
            (await request.ReadTextAsync(LicenceRequestFile.MaxLength, ct) is { } file ? await intake.SubmitAsync(file, actor, ct) : Problems.RequestInvalid).ToResult())
            .Accepts<string>(FileType).Needs(Permission.CreateRequests).Answers<RequestReceipt>("uploadRequest");
    }

    /// <summary>The body as text, or <see langword="null"/> when it is longer than <paramref name="most"/> bytes or not UTF-8.</summary>
    public static async Task<string?> ReadTextAsync(this HttpRequest request, int most, CancellationToken ct)
    {
        if (request.ContentLength > most)
        {
            return null;
        }

        var bytes = new byte[most + 1];
        var length = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
        try
        {
            return length > most ? null : new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 0, length);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
