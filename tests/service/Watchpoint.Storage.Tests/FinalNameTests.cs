using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Storage.Tests;

/// <summary>What every write shares: a file that never replaces another one, and two transactions that met (spec STO §7.5, §7.6).</summary>
[Trait("layer", "U")]
[Trait("spec", "STO")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FinalNameTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-newfile-");

    private string Target => Path.Combine(_root.FullName, "file");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void STO_U_042_A_name_is_given_once_however_many_want_it_at_the_same_time()
    {
        const int Writers = 8;
        for (var round = 0; round < 100; round++)
        {
            var temporary = Enumerable.Range(0, Writers).Select(i => Written(i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
            var named = new bool[Writers];
            using var together = new Barrier(Writers);
            var threads = Enumerable.Range(0, Writers).Select(i => new Thread(() =>
            {
                together.SignalAndWait();
                named[i] = FinalName.TryGiveName(temporary[i], Target);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());

            var winner = Enumerable.Range(0, Writers).Where(i => named[i]).ShouldHaveSingleItem();
            File.ReadAllText(Target).ShouldBe(winner.ToString(System.Globalization.CultureInfo.InvariantCulture));
            temporary.Select(File.Exists).ShouldBe(named.Select(n => !n), "who lost still has the content");
            FinalName.RemoveLeft(Target);
            _root.GetFiles().ShouldHaveSingleItem().Name.ShouldBe("file");
            File.Delete(Target);
        }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void STO_U_043_A_file_system_without_hard_links_does_not_replace_a_file_either()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "renameat2 is a call of Linux.");
        const int Taken = 17;
        File.WriteAllText(Target, "first");
        var second = Written("second");

        FinalName.TryRename(second, Target, out var error).ShouldBeFalse();
        error.ShouldBe(Taken);
        File.ReadAllText(Target).ShouldBe("first");

        File.Delete(Target);
        FinalName.TryRename(second, Target, out _).ShouldBeTrue();
        (File.ReadAllText(Target), File.Exists(second)).ShouldBe(("second", false));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void STO_U_047_An_error_of_the_last_step_says_which_one_as_those_of_the_system_do()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The numbers are those of Linux.");
        const int NameTooLong = 36;
        var temporary = Written("content");

        var refused = Should.Throw<IOException>(() => FinalName.TryGiveName(temporary, Path.Combine(_root.FullName, new string('x', 300))));

        refused.HResult.ShouldBe(NameTooLong);
        Should.Throw<IOException>(() => File.WriteAllText("/dev/full", "x")).HResult.ShouldBe(28, "so does .NET, and who looks at it needs to know one way only");
        File.Exists(temporary).ShouldBeTrue("the content is still there");
        Should.Throw<IOException>(() => FinalName.FlushFolder(Path.Combine(_root.FullName, "gone"))).HResult.ShouldBe(2);
    }

    [Theory]
    [InlineData("40P01", true)]
    [InlineData("40001", true)]
    [InlineData("55P03", true)]
    [InlineData("23505", false)]
    [InlineData("57P01", false)]
    [InlineData(null, false)]
    public void STO_U_044_One_place_knows_how_the_database_says_that_two_transactions_met(string? state, bool met)
    {
        WriteCollision.Is(new StateException(state)).ShouldBe(met);
        WriteCollision.Is(new InvalidOperationException("a save", new InvalidOperationException("an update", new StateException(state)))).ShouldBe(met);
        WriteCollision.IsAnswer(StorageErrors.WriteBusy()).ShouldBeTrue();
        WriteCollision.IsAnswer(CommonErrors.VersionConflict("1", "2")).ShouldBeFalse();
    }

    private string Written(string content)
    {
        var temporary = FinalName.TemporaryFor(Target);
        File.WriteAllText(temporary, content);
        return temporary;
    }

    internal sealed class StateException(string? state) : System.Data.Common.DbException("planned")
    {
        public override string? SqlState => state;
    }
}
