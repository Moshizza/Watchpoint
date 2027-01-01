using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

/// <summary>The key in the chip, against a chip in software (spec LIC §5.4, ADR-005).</summary>
[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class LinuxChipTests
{
    [Fact]
    public async Task LIC_I_012_The_chip_has_the_same_key_after_a_restart_and_no_other_chip_has_it()
    {
        using var chip = await SoftwareChip.StartAsync();
        using var other = await SoftwareChip.StartAsync();

        var key = Key(chip);

        NodeFootprint.IsChipKey(key).ShouldBeTrue();
        Key(chip).ShouldBe(key);
        Key(other).ShouldNotBe(key);
        await chip.StartAgainAsync();
        Key(chip).ShouldBe(key);
    }

    [Fact]
    public async Task LIC_I_012_A_cleared_chip_has_another_key_and_keeps_it()
    {
        using var chip = await SoftwareChip.StartAsync();
        var before = Key(chip);

        chip.Clear();

        var after = Key(chip);
        after.ShouldNotBe(before);
        await chip.StartAgainAsync();
        Key(chip).ShouldBe(after);
    }

    [Fact]
    public async Task LIC_I_012_A_chip_leaves_nothing_behind_however_often_it_is_asked()
    {
        using var chip = await SoftwareChip.StartAsync();

        // It has room for three keys.
        Enumerable.Range(0, 10).Select(_ => Key(chip)).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task LIC_I_012_A_chip_with_an_owner_password_refuses()
    {
        using var chip = await SoftwareChip.StartAsync();
        chip.SetOwnerPassword();

        Should.Throw<ChipException>(() => Key(chip));
    }

    [Fact]
    public void LIC_U_223_A_machine_without_the_device_has_no_chip() =>
        new LinuxChip(Path.Combine(Path.GetTempPath(), "no-such-chip")).Read().ShouldBe(new ChipReading(ChipState.Missing));

    private static string Key(SoftwareChip chip)
    {
        var read = new LinuxChip(open: chip.Open).Read();
        read.State.ShouldBe(ChipState.Present);
        return read.Key!;
    }
}
