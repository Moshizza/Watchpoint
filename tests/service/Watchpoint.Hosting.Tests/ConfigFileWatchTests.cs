using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;
using Shouldly;
using Watchpoint.Host;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
public sealed class ConfigFileWatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wp-config-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// The cause (issue #405): a rename without a new name (Windows, the pair split over two reads) has the root as its
    /// path, and a sub-folder with a one-character name then gives a rooted remainder that is shorter than the root.
    /// When this fails after a package update, the framework's watcher no longer throws.
    /// </summary>
    [Fact]
    public void HST_U_052_The_framework_watcher_throws_for_a_rename_without_a_new_name()
    {
        var root = _root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(root, "d", "x"));
        using var watcher = new PhysicalFilesWatcher(root, new FileSystemWatcher(root), pollForChanges: false);
        var onRenamed = typeof(PhysicalFilesWatcher).GetMethod("OnRenamed", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var thrown = Should.Throw<TargetInvocationException>(() => onRenamed.Invoke(watcher,
            [watcher, new RenamedEventArgs(WatcherChangeTypes.Renamed, root, name: null, oldName: "old")]));

        thrown.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task HST_U_053_Watchpoint_json_is_reloaded_after_an_edit_a_rename_over_it_and_an_atomic_save()
    {
        var path = Path.Combine(_root, "watchpoint.json");
        File.WriteAllText(path, Json("first"));
        var builder = new ConfigurationBuilder();
        Program.ConfigureConfiguration(builder, watchpointJsonPath: path);
        builder.Sources.OfType<JsonConfigurationSource>().Single().FileProvider.ShouldNotBeOfType<PhysicalFileProvider>();
        var config = builder.Build();
        using var disposable = (IDisposable)config;
        config["Node:Name"].ShouldBe("first");

        await ReloadsTo(config, "edited", () => File.WriteAllText(path, Json("edited")));

        var temp = Path.Combine(_root, "watchpoint.json.tmp");
        File.WriteAllText(temp, Json("renamed"));
        await ReloadsTo(config, "renamed", () => File.Move(temp, path, overwrite: true));

        File.WriteAllText(temp, Json("saved"));
        await ReloadsTo(config, "saved", () => File.Replace(temp, path, path + ".bak"));
    }

    [Fact]
    public async Task HST_U_054_Watchpoint_json_in_a_folder_created_later_is_loaded()
    {
        var folder = Path.Combine(_root, "data", "conf");
        var builder = new ConfigurationBuilder();
        Program.ConfigureConfiguration(builder, watchpointJsonPath: Path.Combine(folder, "watchpoint.json"));
        var config = builder.Build();
        using var disposable = (IDisposable)config;

        await ReloadsTo(config, "late", () =>
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "watchpoint.json"), Json("late"));
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"Node\": {\"Na")]
    [InlineData(null)]
    public async Task HST_U_055_A_changed_watchpoint_json_that_cannot_be_read_keeps_the_last_good_settings(string? content)
    {
        var path = Path.Combine(_root, "watchpoint.json");
        File.WriteAllText(path, Json("first"));
        var builder = new ConfigurationBuilder();
        Program.ConfigureConfiguration(builder, watchpointJsonPath: path);
        var config = builder.Build();
        using var disposable = (IDisposable)config;
        if (content is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, content);
        }

        // Said in the log, also when it happened before there was a logger.
        using var logs = new LogCollector();
        builder.Sources.OfType<NodeConfigurationSource>().Single().UseLogger(logs.CreateLogger("Watchpoint.Host"));
        await Eventually.UntilAsync(() => logs.WithEventId(HostingLog.SettingsReloadFailed.Id).Any(), ct: TestContext.Current.CancellationToken);
        config["Node:Name"].ShouldBe("first");
        await ReloadsTo(config, "second", () => File.WriteAllText(path, Json("second")));
    }

    [Fact]
    public async Task HST_U_083_A_node_whose_ids_cannot_be_saved_does_not_start()
    {
        // A comment is read as settings, but the node does not write such a file: the comment would be lost.
        var path = Path.Combine(_root, "watchpoint.json");
        var old = $$"""
            {
              // by hand
              "Paths": { "Data": {{JsonSerializer.Serialize(Path.Combine(_root, "data"))}}, "Logs": {{JsonSerializer.Serialize(Path.Combine(_root, "logs"))}} }
            }
            """;
        await File.WriteAllTextAsync(path, old, TestContext.Current.CancellationToken);

        (await Program.Main(["--config=" + path, "--allow-elevated"]).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBe(Program.ExitCodeConfig);

        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldBe(old);
        Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).ShouldBe(
            [path, Path.Combine(_root, "data"), Path.Combine(_root, "data", DataFolderLock.FileName)], ignoreOrder: true, "nothing was made but the lock, which comes before any id");
    }

    [Fact]
    public void HST_U_056_The_ids_are_written_to_watchpoint_json_in_one_step()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not replace a file that a reader keeps open.");
        var target = Path.Combine(_root, "real.json");
        var path = Path.Combine(_root, "watchpoint.json");
        File.WriteAllText(target, Json("first"));
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target, ownerOnly);
        }

        File.CreateSymbolicLink(path, target);
        using var logs = new LogCollector();
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        var settings = new NodeSettings();
        Program.EnsureIds(settings, path, logs.CreateLogger("Watchpoint.Host")).ShouldBeTrue();

        // Who opened the file before still reads all of the old one.
        reader.ReadToEnd().ShouldBe(Json("first"));
        File.ReadAllText(target).ShouldContain(settings.Node.Id.ToString());
        File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName.ShouldBe(target);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(target).ShouldBe(ownerOnly);
        }

        Directory.GetFiles(_root).Length.ShouldBe(2);
        logs.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void HST_U_078_A_new_watchpoint_json_is_readable_by_the_service_only()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows: the rights of the folder count.");
        var path = Path.Combine(_root, "new", "watchpoint.json");
        using var logs = new LogCollector();

        var settings = new NodeSettings();
        Program.EnsureIds(settings, path, logs.CreateLogger("Watchpoint.Host")).ShouldBeTrue();

        File.ReadAllText(path).ShouldContain(settings.Node.Id.ToString());
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        logs.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("{\"Database\": {\"Databases\": {\"default\": {\"Host\": \"db\"}}}}", 0)]
    public void HST_U_057_A_node_without_a_configured_database_says_that_it_uses_the_default(string content, int warnings)
    {
        var path = Path.Combine(_root, "watchpoint.json");
        File.WriteAllText(path, content);
        var builder = new ConfigurationBuilder();
        Program.ConfigureConfiguration(builder, watchpointJsonPath: path, envSource: new Dictionary<string, string?>());
        var config = builder.Build();
        using var disposable = (IDisposable)config;
        using var logs = new LogCollector();

        Program.WarnDefaultDatabase(config, path, logs.CreateLogger("Watchpoint.Host"));

        logs.WithEventId(HostingLog.DefaultDatabase.Id).Count().ShouldBe(warnings);
    }

    private static string Json(string name) => "{\"Node\": {\"Name\": \"" + name + "\"}}";

    private static async Task ReloadsTo(IConfiguration config, string expected, Action change)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ChangeToken.OnChange(config.GetReloadToken, () =>
        {
            if (config["Node:Name"] == expected)
            {
                seen.TrySetResult();
            }
        });

        GC.Collect(); // the watch must not depend on the garbage collector's timing
        GC.WaitForPendingFinalizers();
        GC.Collect();
        change();

        await seen.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }
}
