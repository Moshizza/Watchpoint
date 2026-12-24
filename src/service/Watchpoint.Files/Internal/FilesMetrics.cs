using System.Diagnostics.Metrics;

namespace Watchpoint.Files.Internal;

internal sealed class FilesMetrics : IDisposable
{
    private readonly Meter _meter = new("Watchpoint.Files");
    private readonly Counter<long> _downloads;

    public FilesMetrics() => _downloads = _meter.CreateCounter<long>("watchpoint.files.downloads", "{downloads}");

    public void Downloaded(string category) => _downloads.Add(1, new KeyValuePair<string, object?>("category", category));

    public void Dispose() => _meter.Dispose();
}
