using System.Reflection;
using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class EmbeddedKeysTests
{
    [Fact]
    public void LIC_U_003_Dev_keys_disabled_without_the_build_flag()
    {
        // This test assembly is built without WATCHPOINT_DEV_KEYS, so the marker attribute must be absent
        // from Watchpoint.Licensing.Format, and the dev key must not be trusted.
        typeof(EmbeddedKeys).Assembly.GetCustomAttribute<DevKeysEnabledAttribute>().ShouldBeNull();
        EmbeddedKeys.AreDevKeysEnabled.ShouldBeFalse();
        EmbeddedKeys.Find(EmbeddedKeys.DevKeyId, DateTimeOffset.UtcNow).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_003_Attribute_is_assembly_scoped_so_CI_can_check_release_builds()
    {
        typeof(DevKeysEnabledAttribute).GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn.ShouldBe(AttributeTargets.Assembly);
    }

    [Fact]
    public void LIC_U_002_Release_key_valid_at_or_after_its_NotBefore()
    {
        EmbeddedKeys.Find("lic-2026-1", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)).ShouldNotBeNull();
        EmbeddedKeys.Find("lic-2026-1", new DateTimeOffset(2025, 12, 31, 23, 59, 59, TimeSpan.Zero)).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_002_Unknown_key_id_returns_null()
    {
        EmbeddedKeys.Find("unknown", DateTimeOffset.UtcNow).ShouldBeNull();
    }
}
