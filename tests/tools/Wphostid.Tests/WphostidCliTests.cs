using System.Text.Json;
using Shouldly;
using Xunit;

namespace Watchpoint.Wphostid.Tests;

public class WphostidCliTests
{
    [Fact]
    public void LIC_U_020_GenerateHostId_returns_32_lowercase_hex_characters()
    {
        var id = WphostidCli.GenerateHostId();
        id.Length.ShouldBe(32);
        id.ShouldMatch("^[0-9a-f]{32}$");
    }

    [Fact]
    public void LIC_U_020_GenerateHostId_is_random_each_call()
    {
        WphostidCli.GenerateHostId().ShouldNotBe(WphostidCli.GenerateHostId());
    }

    [Fact]
    public void LIC_U_020_BuildDocument_hashes_each_component_and_keeps_absent_as_null()
    {
        var document = WphostidCli.BuildDocument("board-raw", "os-raw", null, "0123456789abcdef0123456789abcdef");
        document.HostId.ShouldBe("0123456789abcdef0123456789abcdef");
        document.Board.ShouldNotBeNull();
        document.Board!.Length.ShouldBe(32);
        document.Os.ShouldNotBeNull();
        document.Nic.ShouldBeNull();
    }

    [Fact]
    public void LIC_U_020_Output_file_matches_the_host_id_file_shape_consumed_by_the_node()
    {
        var outDir = Path.Combine(Path.GetTempPath(), "wphostid-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, "hostid");
        var rootDir = Path.Combine(outDir, "root");
        Directory.CreateDirectory(rootDir);
        try
        {
            var exitCode = WphostidCli.Run(["--out", outPath, "--root", rootDir], new StringWriter(), new StringWriter());
            exitCode.ShouldBe(WphostidCli.Ok);
            File.Exists(outPath).ShouldBeTrue();

            using var document = JsonDocument.Parse(File.ReadAllText(outPath));
            var root = document.RootElement;
            root.TryGetProperty("hostId", out var hostId).ShouldBeTrue();
            hostId.GetString()!.Length.ShouldBe(32);
            root.TryGetProperty("board", out _).ShouldBeTrue();
            root.TryGetProperty("os", out _).ShouldBeTrue();
            root.TryGetProperty("nic", out _).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void LIC_U_020_Unknown_argument_returns_usage_exit_code()
    {
        var exitCode = WphostidCli.Run(["--bogus"], new StringWriter(), new StringWriter());
        exitCode.ShouldBe(WphostidCli.Usage);
    }
}
