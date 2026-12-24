using Watchpoint.Files.Contracts;

namespace Watchpoint.Files.Internal.Scanning;

internal sealed class NoopScanner : IFileScanner
{
    public ValueTask<ScanResult> ScanAsync(Stream content, CancellationToken ct) => ValueTask.FromResult(new ScanResult(ScanVerdict.Clean));
}
