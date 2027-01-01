using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

[Trait("layer", "I")]
[Trait("spec", "TST")]
public sealed class DependencyRulesTests
{
    private static IReadOnlyList<ArchAssembly> Solution => SolutionAssemblies.All;

    [Fact]
    public void TST_I_008_Solution_assemblies_are_discovered() =>
        Solution.Select(a => a.Name).ShouldContain(ArchitectureRules.Kernel);

    [Fact]
    public void TST_I_008_ARCH_1_Kernel_depends_on_no_other_Watchpoint_assembly() => ArchitectureRules.Arch1(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_2_No_assembly_depends_on_Host() => ArchitectureRules.Arch2(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_3_Modules_use_other_modules_only_through_contracts() => ArchitectureRules.Arch3(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_4_Internal_namespaces_have_no_public_types() => ArchitectureRules.Arch4(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_5_Only_storage_references_EF_Core_providers() => ArchitectureRules.Arch5(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_6_Integration_Abstractions_depends_only_on_Kernel_and_BCL() => ArchitectureRules.Arch6(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_7_Connectors_do_not_reference_service_modules() => ArchitectureRules.Arch7(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_8_No_controllers() => ArchitectureRules.Arch8(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_9_Error_codes_are_documented() => ArchitectureRules.Arch9(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_10_Event_ids_are_in_range_and_documented() => ArchitectureRules.Arch10(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_11_Permission_codes_are_known() => ArchitectureRules.Arch11(Solution).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_12_Sqlite_test_contexts_do_not_track_like_production() => TrackingRule.Violations(RepositoryPaths.Root).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_13_Modules_that_store_calendars_report_their_uses() => CalendarRule.Violations(Solution, RepositoryPaths.Root).ShouldBeEmpty();

    [Fact]
    public void TST_I_008_ARCH_15_A_migration_only_adds()
    {
        MigrationRule.Violations(RepositoryPaths.Root).ShouldBeEmpty();
        MigrationRule.Files(RepositoryPaths.Root).Count().ShouldBeGreaterThan(50, "the rule still finds the migrations");
    }

    [Fact]
    public void TST_I_008_ARCH_16_Every_reader_of_property_values_says_what_it_does_with_personal_data()
    {
        StateReadersRule.Violations(RepositoryPaths.Root).ShouldBeEmpty();
        StateReadersRule.Stale(RepositoryPaths.Root).ShouldBeEmpty("the list names only what reads values");
    }

    [Fact]
    public void TST_I_008_ARCH_14_Live_subscriptions_keep_their_updates_in_order()
    {
        LiveOrderRule.Violations(Solution).ShouldBeEmpty();
        Solution.SelectMany(LiveOrderRule.Implementations).Count().ShouldBe(4, "the rule still finds the base and its three exceptions");
    }
}
