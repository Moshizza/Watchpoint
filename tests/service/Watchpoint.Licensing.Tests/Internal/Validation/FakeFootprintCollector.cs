using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

internal sealed class FakeFootprintCollector(Result<Footprint>? result = null) : IFootprintCollector
{
    public static readonly Footprint MatchingFootprint = Footprint.Create(new Dictionary<FootprintComponentKind, string?>
    {
        [FootprintComponentKind.Board] = "aaaa",
        [FootprintComponentKind.Cpu] = "bbbb",
        [FootprintComponentKind.Os] = "cccc",
        [FootprintComponentKind.Disk] = "dddd",
        [FootprintComponentKind.Nic] = "eeee",
    });

    public static readonly Footprint NonMatchingFootprint = Footprint.Create(new Dictionary<FootprintComponentKind, string?>
    {
        [FootprintComponentKind.Board] = "zzzz",
        [FootprintComponentKind.Cpu] = "yyyy",
        [FootprintComponentKind.Os] = "xxxx",
        [FootprintComponentKind.Disk] = "wwww",
        [FootprintComponentKind.Nic] = "vvvv",
    });

    private readonly Result<Footprint> _result = result ?? MatchingFootprint;

    /// <summary>What it reads from now on.</summary>
    public FootprintReading? Reading { get; set; }

    public VirtualisationKind Kind { get; set; }

    public Result<FootprintReading> Collect() => Reading is not null ? Reading : _result.IsSuccess ? FootprintReading.Of(_result.Value) : _result.Error;

    public VirtualisationKind Virtualisation() => Kind;
}
