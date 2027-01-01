using System.Text.Json;
using Shouldly;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>The colours of a site (spec REG §4, #937).</summary>
[Trait("layer", "U")]
[Trait("spec", "REG")]
public sealed class SiteColoursTests
{
    private sealed record PoorCase(string Name, double Ratio, double Needed);

    private sealed record Case(string Skin, string Theme, Dictionary<string, string> Own, PoorCase[] Poor, string[] Usable);

    private static SiteAppearance Look(string skin, string theme, params (string Name, string Colour)[] colours) =>
        new(skin) { Colours = new Dictionary<string, IReadOnlyDictionary<string, string>> { [theme] = colours.ToDictionary(c => c.Name, c => c.Colour) } };

    private static string[] Check(SiteAppearance? chosen, SiteAppearance? stored = null) => [.. SiteColours.Check(chosen, stored, "/a").Select(e => $"{e.Path} {e.Code}")];

    [Fact]
    public void REG_U_128_A_colour_is_judged_as_the_user_interface_judges_it()
    {
        using var file = typeof(SiteColoursTests).Assembly.GetManifestResourceStream("own-colours.json")!;
        var cases = JsonSerializer.Deserialize<Case[]>(file, JsonSerializerOptions.Web)!;
        cases.Length.ShouldBeGreaterThan(10);
        foreach (var one in cases)
        {
            var readable = one.Own.Where(c => SiteColours.Names.Contains(c.Key) && c.Value is ['#', _, _, _, _, _, _]).ToDictionary();
            SiteColours.Poor(one.Skin, one.Theme, readable).Select(p => new PoorCase(p.Name, Math.Round(p.Ratio, 2, MidpointRounding.AwayFromZero), p.Needed))
                .ShouldBe(one.Poor, $"{one.Skin} {one.Theme}");
            SiteColours.Usable(one.Skin, one.Theme, one.Own).Keys.ShouldBe(one.Usable);
        }

        SiteColours.Names.Count.ShouldBe(19);
    }

    [Fact]
    public void REG_U_129_Only_what_is_new_is_refused()
    {
        Check(Look("dawn", "dark", ("state-normal", "#4488ff"), ("side", "#101c2c"))).ShouldBeEmpty();
        Check(Look("dawn", "dark", ("sky", "#4488ff"), ("side", "red"), ("bar", "#12345"), ("state-alarm", "#802020"))).ShouldBe(
        [
            "/a/colours/dark/sky common.value.not_allowed",
            "/a/colours/dark/side common.value.invalid_format",
            "/a/colours/dark/bar common.value.invalid_format",
            "/a/colours/dark/state-alarm registry.site.colour_unreadable",
        ]);
        Check(Look("dawn", "sepia")).ShouldBe(["/a/colours/sepia common.value.not_allowed"]);
        var error = SiteColours.Check(Look("dawn", "dark", ("state-alarm", "#802020")), null, "").ShouldHaveSingleItem();
        error.Args["ratio"].ShouldBe(1.1);
        error.Args["needed"].ShouldBe(3d);

        // Published already, by a version with other skins or other names: nothing else is refused because of it.
        var old = Look("dawn", "dark", ("state-alarm", "#802020"), ("sky", "#ffffff"));
        Check(old, old).ShouldBeEmpty();
        Check(Look("dawn", "dark", ("state-alarm", "#802020"), ("state-normal", "#4488ff")), old).ShouldBeEmpty();
        Check(Look("dawn", "dark", ("state-alarm", "#802021")), old).ShouldBe(["/a/colours/dark/state-alarm registry.site.colour_unreadable"]);
        Check(Look("ocean", "dark", ("state-alarm", "#802020")), old).ShouldBe(["/a/colours/dark/state-alarm registry.site.colour_unreadable"]);
    }

    [Fact]
    public void REG_U_130_A_state_has_the_colour_of_the_site_where_it_can_be_used()
    {
        var skin = SiteColours.Signals(null, "light");
        skin.Count.ShouldBe(14);
        var own = SiteColours.Signals(Look("neon", "light", ("state-normal", "#0a6b32"), ("prio-critical", "#ffeeee")), "light");
        own["state-normal"].ShouldBe("#0a6b32");
        own.Where(c => c.Value != skin[c.Key]).Select(c => c.Key).ShouldBe(["state-normal"]);
    }

    [Fact]
    public void REG_U_131_The_colours_come_back_from_the_column_as_they_were_written()
    {
        var look = Look("ocean", "light", ("side", "#eef4ff"));
        // A node that does not know the colours writes its own column only.
        RegistryAppearance.Write(look).ShouldBe("""{"skin":"ocean"}""");
        var read = RegistryAppearance.Read(RegistryAppearance.Write(look), RegistryAppearance.WriteColours(look))!;
        read.Skin.ShouldBe("ocean");
        read.Colours!["light"]["side"].ShouldBe("#eef4ff");
        RegistryAppearance.WriteColours(new("ocean")).ShouldBeNull();
        foreach (var broken in new[] { "7", "no json", """{"dark":7}""" })
        {
            RegistryAppearance.Read("""{"skin":"ocean"}""", broken).ShouldBe(new SiteAppearance("ocean"));
        }

        RegistryAppearance.Read("""{"skin":"ocean"}""", """{"dark":null,"light":{"side":null}}""")!.Colours!["light"].ShouldBeEmpty();
    }
}
