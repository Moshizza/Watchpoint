using System.Text.Json;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Primitives;
using Watchpoint.Hosting;

namespace Watchpoint.Host;

/// <summary>
/// <c>watchpoint.json</c> as a configuration source (spec HST §4). The framework's provider drops every setting when the
/// file it reloads is missing, empty or half written, so that a module bound at that moment gets its defaults (#452).
/// This one keeps the last good settings, logs <c>HST1106</c> and tries again at the next change; new settings replace
/// the old ones in one step.
/// </summary>
internal sealed class NodeConfigurationSource : JsonConfigurationSource
{
    private readonly Lock _gate = new();
    private readonly List<string> _unreported = [];
    private ILogger? _logger;

    public override IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        EnsureDefaults(builder);
        return new Provider(this);
    }

    /// <summary>Logs the failed reloads from now on, and those that came before there was a logger.</summary>
    /// <param name="logger">The logger.</param>
    public void UseLogger(ILogger logger)
    {
        lock (_gate)
        {
            _logger = logger;
            foreach (var reason in _unreported)
            {
                HostingLog.LogSettingsReloadFailed(logger, Path ?? string.Empty, reason);
            }

            _unreported.Clear();
        }
    }

    private void ReloadFailed(string reason)
    {
        lock (_gate)
        {
            if (_logger is null)
            {
                _unreported.Add(reason);
                return;
            }

            HostingLog.LogSettingsReloadFailed(_logger, Path ?? string.Empty, reason);
        }
    }

    private sealed class Provider : ConfigurationProvider, IDisposable
    {
        private readonly NodeConfigurationSource _source;
        private readonly Lock _reloading = new();
        private readonly IDisposable? _watch;
        private bool _hasFile;

        public Provider(NodeConfigurationSource source)
        {
            _source = source;
            if (source is { ReloadOnChange: true, FileProvider: { } files, Path: { } path })
            {
                _watch = ChangeToken.OnChange(() => files.Watch(path), Reload);
            }
        }

        public override void Load()
        {
            if (Read() is { } settings)
            {
                Data = settings;
                _hasFile = true;
            }
            else if (!_source.Optional)
            {
                throw new FileNotFoundException($"The configuration file '{_source.Path}' was not found.", _source.Path);
            }
        }

        public void Dispose() => _watch?.Dispose();

        /// <summary>The settings of the file, or <see langword="null"/> when there is no file.</summary>
        private IDictionary<string, string?>? Read()
        {
            var file = _source.FileProvider?.GetFileInfo(_source.Path ?? string.Empty);
            if (file is not { Exists: true })
            {
                return null;
            }

            using var stream = file.PhysicalPath is { } path
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
                : file.CreateReadStream();
            try
            {
                return new Parser().Parse(stream);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                throw new InvalidDataException($"Failed to load configuration from file '{file.PhysicalPath ?? file.Name}'.", ex);
            }
        }

        private void Reload()
        {
            // An editor may write in several steps: wait a little, as the framework does. Each later step signals again.
            Thread.Sleep(_source.ReloadDelay);
            lock (_reloading)
            {
                try
                {
                    if (Read() is { } settings)
                    {
                        Data = settings;
                        _hasFile = true;
                    }
                    else
                    {
                        if (_hasFile)
                        {
                            _source.ReloadFailed("the file does not exist");
                        }

                        return;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    _source.ReloadFailed(ex.GetBaseException() is JsonException json ? json.Message : ex.Message);
                    return;
                }
            }

            OnReload();
        }
    }

    /// <summary>The framework's JSON to settings conversion.</summary>
    private sealed class Parser() : JsonStreamConfigurationProvider(new JsonStreamConfigurationSource())
    {
        public IDictionary<string, string?> Parse(Stream stream)
        {
            Load(stream);
            return Data;
        }
    }
}
