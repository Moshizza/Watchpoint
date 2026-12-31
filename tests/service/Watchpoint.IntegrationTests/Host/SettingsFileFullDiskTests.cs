using System.Text.Json;
using Shouldly;
using Watchpoint.Hosting;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>Writing <c>watchpoint.json</c> on a disk that is really full (spec HST §4, #927).</summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
public sealed class SettingsFileFullDiskTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HST_I_017_A_full_disk_leaves_the_old_settings_file_complete(bool mountedByItself)
    {
        var folder = Directory.CreateTempSubdirectory("wp-settings-").FullName;
        try
        {
            using var disk = SmallDisk.Create(Path.Combine(folder, "disk"), 1);
            var file = Path.Combine(disk.Path, "watchpoint.json");
            var path = file;

            // Almost a whole block of the disk: the ids make it longer than that.
            var old = "{\"Node\":{\"Name\":\"" + new string('n', 4060) + "\"}}";
            File.WriteAllText(file, old);
            if (mountedByItself)
            {
                path = Path.Combine(folder, "watchpoint.json");
                File.WriteAllText(path, string.Empty);
                disk.MountFile(file, path);
            }

            try
            {
                disk.Fill();
                using var logs = new LogCollector();
                var settings = new NodeSettings();
                var id = Watchpoint.Host.Program.EnsureNodeId(settings, path, logs.CreateLogger("Watchpoint.Host"));

                File.ReadAllText(file).ShouldBe(old);
                logs.WithEventId(HostingLog.NodeIdPersistFailed.Id).ShouldHaveSingleItem();
                settings.Node.Id.ShouldBe(id);
                Leftovers(folder).ShouldBeEmpty();

                // With room again it is written, in both cases.
                File.Delete(Path.Combine(disk.Path, "filler"));
                settings.Node.Id = Guid.Empty;
                id = Watchpoint.Host.Program.EnsureNodeId(settings, path, logs.CreateLogger("Watchpoint.Host"));

                using var written = JsonDocument.Parse(File.ReadAllText(file));
                written.RootElement.GetProperty("Node").GetProperty("Id").GetGuid().ShouldBe(id);
                written.RootElement.GetProperty("Node").GetProperty("Name").GetString()!.Length.ShouldBe(4060);
                logs.WithEventId(HostingLog.NodeIdPersistFailed.Id).ShouldHaveSingleItem();
                Leftovers(folder).ShouldBeEmpty();

                // A new content that is shorter than the old one leaves nothing of it.
                File.WriteAllText(path, "{" + new string(' ', 9000) + "}");
                settings.Node.Id = Guid.Empty;
                id = Watchpoint.Host.Program.EnsureNodeId(settings, path, logs.CreateLogger("Watchpoint.Host"));
                var text = File.ReadAllText(file);
                text.ShouldContain(id.ToString());
                text.ShouldEndWith("}");
                text.Length.ShouldBeLessThan(100);
            }
            finally
            {
                if (mountedByItself)
                {
                    disk.Unmount(path);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string[] Leftovers(string folder) => Directory.GetFiles(folder, "*.tmp", SearchOption.AllDirectories);
}
