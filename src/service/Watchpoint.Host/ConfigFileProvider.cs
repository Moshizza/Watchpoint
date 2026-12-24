using System.Collections.Concurrent;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;

namespace Watchpoint.Host;

/// <summary>
/// Serves and watches one configuration file (spec HST §4). Replaces the watcher of <see cref="PhysicalFileProvider"/>,
/// which watches the whole tree under the file's folder and, in <c>Microsoft.Extensions.FileProviders.Physical</c> 10.0,
/// can throw on a thread-pool thread for a rename below it, which ends the process.
/// <para>
/// Each <see cref="Watch"/> call starts a one-shot watcher on the folder itself (no sub-folders) that signals on any
/// event naming the file, and on a watcher error. The configuration provider asks for the next token before it reads
/// the file again, so no edit is lost in between. While the folder does not exist, its nearest existing parent is
/// watched for the next folder on the way down.
/// </para>
/// </summary>
internal sealed class ConfigFileProvider(string folder) : IFileProvider
{
    // A FileSystemWatcher does not keep itself alive: unreferenced, it is collected and stops raising events.
    private readonly ConcurrentDictionary<OneShotWatch, bool> _active = new();

    public IFileInfo GetFileInfo(string subpath) => new PhysicalFileInfo(new FileInfo(Path.Combine(folder, subpath)));

    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

    public IChangeToken Watch(string filter)
    {
        var watched = folder;
        var name = filter;
        while (!Directory.Exists(watched) && Path.GetDirectoryName(watched) is { } parent)
        {
            name = Path.GetFileName(watched);
            watched = parent;
        }

        var watch = new OneShotWatch(watched, name, finished => _active.TryRemove(finished, out _));
        _active[watch] = true;
        watch.Start(); // only now: a watch that signals at once must find itself to remove
        return watch.Token;
    }

    private sealed class OneShotWatch : IDisposable
    {
        private readonly CancellationTokenSource _changed = new();
        private readonly FileSystemWatcher _watcher;
        private readonly string _name;
        private readonly Action<OneShotWatch> _finished;
        private int _signalled;

        public OneShotWatch(string folder, string name, Action<OneShotWatch> finished)
        {
            _name = name;
            _finished = finished;
            Token = new CancellationChangeToken(_changed.Token);
            _watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            _watcher.Created += OnEvent;
            _watcher.Changed += OnEvent;
            _watcher.Deleted += OnEvent;
            _watcher.Renamed += OnRenamed;
            _watcher.Error += (_, _) => Signal();
        }

        public IChangeToken Token { get; }

        public void Start() => _watcher.EnableRaisingEvents = true;

        // The handlers compare names only: no path arithmetic, so nothing here can throw.
        private bool Matches(string? name) => string.IsNullOrEmpty(name) || string.Equals(name, _name, StringComparison.OrdinalIgnoreCase);

        private void OnEvent(object sender, FileSystemEventArgs e)
        {
            if (Matches(e.Name))
            {
                Signal();
            }
        }

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            if (Matches(e.Name) || Matches(e.OldName))
            {
                Signal();
            }
        }

        public void Dispose()
        {
            _watcher.Dispose();
            _changed.Dispose();
        }

        private void Signal()
        {
            if (Interlocked.Exchange(ref _signalled, 1) != 0)
            {
                return;
            }

            // Off the watcher's thread, and as a task: a callback that throws (a file that no longer parses) stays in
            // the unobserved task, as with the framework's own watcher.
            _ = Task.Run(() =>
            {
                _watcher.Dispose(); // no more events while the file is read
                try
                {
                    _changed.Cancel();
                }
                finally
                {
                    _finished(this);
                    Dispose();
                }
            });
        }
    }
}
