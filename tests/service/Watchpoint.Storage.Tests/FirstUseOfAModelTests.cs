using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Xunit;

namespace Watchpoint.Storage.Tests;

/// <summary>
/// The first use of a context builds the tables of its model, and several parts of a node can be the first at the same moment (#891). Entity Framework
/// before 10.0.16 let one of them fail with "The model must be finalized", when another one finished between its two looks at the model.
/// </summary>
public sealed class FirstUseOfAModelTests
{
    [Fact]
    public void STO_U_041_A_first_use_works_when_another_one_finishes_in_the_middle_of_it()
    {
        using var db = new ThingContext();
        var between = DispatchProxy.Create<IModel, OtherFinishesFirst>();
        ((OtherFinishesFirst)(object)between).Model = db.Model;

        var tables = between.GetRelationalModel();

        ((OtherFinishesFirst)(object)between).Finished.ShouldBeTrue("the other use must have finished in the middle, or this test shows nothing");
        tables.Tables.Single().Name.ShouldBe("Things");
        tables.ShouldBeSameAs(db.Model.GetRelationalModel());
    }

    /// <summary>The model as the slower of two threads sees it: after its first look, which finds nothing yet, the faster one builds the tables.</summary>
    public class OtherFinishesFirst : DispatchProxy
    {
        /// <summary>Gets or sets the model both use.</summary>
        public IModel Model { get; set; } = null!;

        /// <summary>Gets a value indicating whether the faster one was there.</summary>
        public bool Finished { get; private set; }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var answer = targetMethod!.Invoke(Model, args);
            if (!Finished && answer is null && targetMethod.Name.StartsWith("FindRuntimeAnnotation", StringComparison.Ordinal))
            {
                Finished = true;
                Model.GetRelationalModel();
            }

            return answer;
        }
    }

    private sealed class ThingContext : DbContext
    {
        public DbSet<Thing> Things => Set<Thing>();

        // Without the shared provider the model is a new one: no other test has used it yet.
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite("Data Source=:memory:").UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).EnableServiceProviderCaching(false);
    }

    private sealed class Thing
    {
        public int Id { get; set; }
    }
}
