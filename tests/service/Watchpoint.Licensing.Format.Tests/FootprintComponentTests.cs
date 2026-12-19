using System.Security.Cryptography;
using System.Text;
using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class FootprintComponentTests
{
    [Fact]
    public void LIC_U_016_Hash_follows_the_wp_fp_v1_formula()
    {
        var hash = FootprintComponent.Hash(FootprintComponentKind.Board, "ABC123");
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("wp-fp-v1|board|ABC123")))[..32];
        hash.ShouldBe(expected);
        hash.Length.ShouldBe(32);
    }

    [Fact]
    public void LIC_U_016_Normalisation_trims_and_upper_cases_before_hashing()
    {
        FootprintComponent.NormalizeAndHash(FootprintComponentKind.Cpu, "  abc-123  ")
            .ShouldBe(FootprintComponent.NormalizeAndHash(FootprintComponentKind.Cpu, "ABC-123"));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF")]
    [InlineData("To be filled by O.E.M.")]
    [InlineData("")]
    [InlineData(null)]
    public void LIC_U_016_Placeholder_values_are_treated_as_absent(string? raw)
    {
        FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, raw).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_016_Different_components_hash_the_same_value_differently()
    {
        FootprintComponent.Hash(FootprintComponentKind.Board, "X").ShouldNotBe(FootprintComponent.Hash(FootprintComponentKind.Cpu, "X"));
    }

    [Fact]
    public void LIC_U_016_Hash_output_never_contains_the_raw_value()
    {
        // There is no ILogger (or any other sink) reachable from Hash/NormalizeAndHash: the raw value is consumed
        // only by SHA-256 and never returned or exposed, so it structurally cannot reach a log.
        const string raw = "SERIAL-1234567890-SECRET";
        var hash = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, raw);
        hash.ShouldNotBeNull();
        hash.ShouldNotContain(raw);
        hash.ShouldNotContain(raw.ToUpperInvariant());
    }
}
