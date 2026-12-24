using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;
using Shouldly;
using Watchpoint.Host;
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
