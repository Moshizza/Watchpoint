using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class EditionsTests
{
    [Fact]
    public void LIC_U_005_Known_edition_defaults_apply_when_payload_omits_quotas()
    {
        var resolved = Editions.ResolveQuotas("professional", new LicenceQuotas());
        resolved.DeviceUnits.ShouldBe(500m);
        resolved.DesktopSeats.ShouldBe(8);
    }

    [Fact]
    public void LIC_U_005_Explicit_payload_quota_overrides_the_edition_default()
    {
        var resolved = Editions.ResolveQuotas("professional", new LicenceQuotas(DeviceUnits: 1200));
        resolved.DeviceUnits.ShouldBe(1200m);
        resolved.DesktopSeats.ShouldBe(8); // not overridden, keeps the edition default
    }

    [Fact]
    public void LIC_U_005_Unknown_edition_has_no_defaults_but_explicit_values_still_apply()
    {
        var resolved = Editions.ResolveQuotas("bespoke", new LicenceQuotas(DeviceUnits: 42));
        resolved.DeviceUnits.ShouldBe(42m);
        resolved.DesktopSeats.ShouldBeNull();
    }

    [Fact]
    public void LIC_U_005_Features_are_the_union_of_edition_defaults_and_payload()
    {
        var resolved = Editions.ResolveFeatures("professional", ["int.salto"]);
        resolved.ShouldContain("opt.scripting");
        resolved.ShouldContain("int.salto");
    }
}
