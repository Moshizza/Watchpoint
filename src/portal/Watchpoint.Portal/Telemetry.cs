using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Watchpoint.Portal.Requests;

namespace Watchpoint.Portal;

/// <summary>What the portal counts (spec LPT §11). No name, address or id is in it.</summary>
internal sealed class PortalMeter(IMeterFactory factory)
{
    public const string Name = "Watchpoint.Portal";
    private readonly Counter<long> _requests = factory.Create(Name).CreateCounter<long>("portal.requests", description: "Requests that reached a status");
    private readonly Histogram<double> _review = factory.Create(Name).CreateHistogram(
        "portal.review.duration", "h", "From the arrival of a request to its decision", advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 4, 8, 24, 48, 72, 120, 240] });
    private readonly Counter<long> _signer = factory.Create(Name).CreateCounter<long>("portal.signer.answers", description: "Answers of the signer");
    private readonly Counter<long> _mails = factory.Create(Name).CreateCounter<long>("portal.mails.not_sent", description: "E-mails that were not sent");

    public void Reached(RequestStatus status) => _requests.Add(1, new KeyValuePair<string, object?>("status", status.ToString()));

    public void Decided(RequestStatus status, TimeSpan after)
    {
        Reached(status);
        _review.Record(after.TotalHours, new KeyValuePair<string, object?>("status", status.ToString()));
    }

    public void Answered(Grpc.Core.StatusCode code) => _signer.Add(1, new KeyValuePair<string, object?>("code", code.ToString()));

    public void MailNotSent() => _mails.Add(1);
}

internal static class Telemetry
{
    // The id of a request in a path is all that a site needs to read its answer, so a trace has the pattern of the path and never the path.
    private static readonly string[] _private = ["url.path", "url.query", "client.address", "user_agent.original"];

    public static void Add(IServiceCollection services, TelemetryOptions options)
    {
        services.AddSingleton<PortalMeter>();
        if (options.Endpoint is not { Length: > 0 } endpoint)
        {
            return;
        }

        services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddMeter(PortalMeter.Name).AddAspNetCoreInstrumentation().AddRuntimeInstrumentation())
            .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation(requests =>
            {
                requests.Filter = context => !context.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal);
                requests.EnrichWithHttpResponse = (activity, _) => Array.ForEach(_private, name => activity.SetTag(name, null));
            }))
            .UseOtlpExporter(OpenTelemetry.Exporter.OtlpExportProtocol.Grpc, new Uri(endpoint));
    }
}
