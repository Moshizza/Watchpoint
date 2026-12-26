using System.Diagnostics.Metrics;

namespace Watchpoint.Video.Internal;

/// <summary>The metrics of video (spec VID §12).</summary>
internal sealed class VideoMetrics : IDisposable
{
    public const string MeterName = "Watchpoint.Video";

    private readonly Meter _meter;
    private readonly Counter<long> _tickets;
    private readonly Counter<long> _ptz;
    private Func<int> _live = () => 0;
    private Func<int> _playback = () => 0;
    private Func<int> _viewers = () => 0;

    public VideoMetrics(IMeterFactory? factory = null)
    {
        _meter = factory?.Create(MeterName) ?? new Meter(MeterName);
        _tickets = _meter.CreateCounter<long>("watchpoint.video.tickets", description: "Tickets, by what became of them");
        _ptz = _meter.CreateCounter<long>("watchpoint.video.ptz.commands", description: "Operations of people on cameras, by what became of them");
        _meter.CreateObservableGauge("watchpoint.video.streams",
            () => new[] { new Measurement<int>(_live(), new KeyValuePair<string, object?>("kind", "live")), new Measurement<int>(_playback(), new KeyValuePair<string, object?>("kind", "playback")) },
            description: "Streams registered in the media gateway");
        _meter.CreateObservableGauge("watchpoint.video.viewers", () => _viewers(), description: "Open viewers");
    }

    public void Observe(Func<int> live, Func<int> playback, Func<int> viewers) => (_live, _playback, _viewers) = (live, playback, viewers);

    public void Ticket(string outcome) => _tickets.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Ptz(string outcome) => _ptz.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Dispose() => _meter.Dispose();
}
