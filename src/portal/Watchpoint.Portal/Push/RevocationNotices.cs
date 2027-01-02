using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Push;

/// <summary>
/// Tells the push relay which licences were taken back (spec PSH §3.9). What it was not told yet is in the database, so nothing is lost when
/// the relay or the portal is away: it is tried again every ten minutes.
/// </summary>
internal sealed partial class RevocationNotices(
    IServiceScopeFactory scopes, IHttpClientFactory clients, PushKey key, IOptions<PortalOptions> options, TimeProvider time, ILogger<RevocationNotices> logger) : BackgroundService
{
    public const string Client = "pushRelay";
    private static readonly TimeSpan _again = TimeSpan.FromMinutes(10);
    private readonly Channel<bool> _now = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>A licence was taken back: the relay should hear it at once.</summary>
    public void Wake() => _now.Writer.TryWrite(true);

    /// <summary>
    /// Tells everything that waits, and gives the number of licences that the relay took. One that it refuses does not hold up the others; when
    /// it cannot be reached, the round ends.
    /// </summary>
    public async Task<int> TellAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var waiting = await db.Licences.Where(l => l.RevokedAt != null && l.RelayToldAt == null)
            .GroupBy(l => l.LicenceId).Select(l => new { LicenceId = l.Key, RevokedAt = l.Max(x => x.RevokedAt)!.Value }).OrderBy(l => l.RevokedAt).ToListAsync(ct);
        var told = 0;
        foreach (var licence in waiting)
        {
            if (await SendAsync(new PushLicenceRevocation(licence.LicenceId, licence.RevokedAt), ct) is { } refusal)
            {
                LogRefused(licence.LicenceId, (int)refusal);
                continue;
            }

            var now = time.GetUtcNow();
            await db.Licences.Where(l => l.LicenceId == licence.LicenceId && l.RevokedAt <= licence.RevokedAt).ExecuteUpdateAsync(l => l.SetProperty(x => x.RelayToldAt, now), ct);
            LogTold(licence.LicenceId);
            told++;
        }

        return told;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (key.IsSet && !string.IsNullOrEmpty(options.Value.PushRelay.Address))
        {
            try
            {
                await TellAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogFailed(e is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString(CultureInfo.InvariantCulture) : e.GetType().Name);
            }

            using var over = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            await Task.WhenAny(_now.Reader.WaitToReadAsync(over.Token).AsTask(), Task.Delay(_again, time, over.Token));
            await over.CancelAsync();
            stoppingToken.ThrowIfCancellationRequested();
            _now.Reader.TryRead(out _);
        }
    }

    /// <returns>With what the relay refused it, or <see langword="null"/>.</returns>
    private async Task<HttpStatusCode?> SendAsync(PushLicenceRevocation revocation, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(revocation, JsonSerializerOptions.Web);
        var at = time.GetUtcNow().ToUnixTimeMilliseconds();
        var content = PushRelaySignature.Content("POST", PushLicenceRevocation.Path, key.Id, at, body);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.Value.PushRelay.Address!), PushLicenceRevocation.Path)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add(PushRelaySignature.SiteHeader, key.Id);
        request.Headers.Add(PushRelaySignature.TimeHeader, at.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(PushRelaySignature.SignatureHeader, Convert.ToBase64String(Signatures.Sign(content, key.Value)));
        using var client = clients.CreateClient(Client);
        using var answer = await client.SendAsync(request, ct);
        if (answer.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.TooManyRequests)
        {
            return answer.StatusCode;
        }

        answer.EnsureSuccessStatusCode();
        return null;
    }

    [LoggerMessage(6014, LogLevel.Information, "The push relay knows that licence {LicenceId} was taken back")]
    private partial void LogTold(string licenceId);

    [LoggerMessage(6055, LogLevel.Warning, "The push relay refused to hear that licence {LicenceId} was taken back ({Status}); it is tried again")]
    private partial void LogRefused(string licenceId, int status);

    [LoggerMessage(6054, LogLevel.Warning, "The push relay was not told which licences were taken back; it is tried again: {Error}")]
    private partial void LogFailed(string error);
}
