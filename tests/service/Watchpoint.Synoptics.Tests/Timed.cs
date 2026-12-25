using Xunit;

namespace Watchpoint.Synoptics.Tests;

/// <summary>Tests that time one operation run alone, so that other tests do not count against it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Timed
{
    public const string Name = "timed";
}
