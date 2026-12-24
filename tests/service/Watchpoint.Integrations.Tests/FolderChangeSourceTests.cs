using Shouldly;
using Watchpoint.Integrations.Internal.Packages;

namespace Watchpoint.Integrations.Tests;

[Trait("layer", "U")]
public sealed class FolderChangeSourceTests
{
    [Fact]
    public async Task IRT_U_083_After_a_watcher_error_the_folder_is_watched_again_and_nothing_leaves_the_handler()
    {
        var folder = Directory.CreateTempSubdirectory("wp-packages-").FullName;
        try
        {
            using var source = new FileSystemFolderChangeSource(folder);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? reported = null;
            source.Overflowed += error =>
            {
                reported = error;
                throw new InvalidOperationException("a failing subscriber");
            };
            source.Changed += () => changed.TrySetResult();
            source.Start();
            Directory.Delete(folder, recursive: true); // the watch is lost with the folder

            var lost = new InternalBufferOverflowException();
            source.OnError(lost);

            reported.ShouldBe(lost);
            File.WriteAllText(Path.Combine(folder, "a.wpkg"), "x");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
