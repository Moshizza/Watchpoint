using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Host;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>The modules that receive the records of a partition do so in an order that the specs say, not the one in which they were registered (spec PIP §7.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class SubscriberOrderTests
{
    [Fact]
    public void PIP_U_166_No_two_subscribers_of_the_product_share_an_order()
    {
        using var app = Program.ComposeForInspection();

        var subscribers = app.Services.GetServices<IPartitionSubscriber>().ToList();

        subscribers.Count.ShouldBeGreaterThan(4);
        subscribers.GroupBy(s => s.Order).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(s => s.Name))}")
            .ShouldBeEmpty("a new subscriber takes a free number and is added to the list in PIP §7.3");
    }
}
