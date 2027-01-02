using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Watchpoint.PushRelay.Push;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay;

/// <summary>What the relay counts (spec PSH §3.8). No site and no phone is in it; what a site sends is in the quotas.</summary>
internal sealed class RelayMeter(IMeterFactory factory)
{
    public const string Name = "Watchpoint.PushRelay";
    private readonly Counter<long> _messages = factory.Create(Name).CreateCounter<long>("pushrelay.messages", description: "Messages and what became of them");
    private readonly Histogram<double> _duration = factory.Create(Name).CreateHistogram<double>("pushrelay.provider.duration", "s", "How long Apple or Google took for a message");

    public void Answered(PushPlatform? platform, PushPriority priority, PushResult result) => _messages.Add(
        1, new KeyValuePair<string, object?>("platform", platform is { } p ? Names.Of(p) : "unknown"), new("priority", Names.Of(priority)), new("result", Names.Of(result)));

    public void Took(PushPlatform platform, TimeSpan time) => _duration.Record(time.TotalSeconds, new KeyValuePair<string, object?>("platform", Names.Of(platform)));
}

internal static class Telemetry
{
    /// <summary>Metrics go to the company's collector when its address is set, else nowhere. There are no traces: they would have addresses.</summary>
    public static void Add(IServiceCollection services, string? endpoint)
    {
        services.AddSingleton<RelayMeter>();
        if (endpoint is { Length: > 0 })
        {
            services.AddOpenTelemetry()
                .WithMetrics(metrics => metrics.AddMeter(RelayMeter.Name).AddAspNetCoreInstrumentation().AddRuntimeInstrumentation())
                .UseOtlpExporter(OpenTelemetry.Exporter.OtlpExportProtocol.Grpc, new Uri(endpoint));
        }
    }
}
