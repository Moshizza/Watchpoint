using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Video (spec VID): the media gateway beside the service and the streams of cameras.</summary>
public sealed class VideoModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Video";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">A <c>Video</c> setting is invalid (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        VideoSettings settings;
        try
        {
            settings = context.Configuration.GetSection(VideoSettings.SectionName).Get<VideoSettings>() ?? new VideoSettings();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }

        if (settings.Problem() is { } problem)
        {
            throw new InvalidSettingsException(Name, problem);
        }

        Watchpoint.Video.VideoModule.AddWatchpointVideo(services, settings, context.Node.Node.Name, context.Paths.Data, context.Paths.Binaries);
        services.AddSingleton<IGatewayProcess, SupervisedGateway>();
        services.AddSingleton(new PtzOptions(settings.PtzHoldTime));
        services.AddStartupTask<VideoStartupTask>();
        services.AddShutdownTask<VideoShutdownTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapVideoEndpoints();
}

/// <summary>Starts the media gateway (phase <c>Runtime</c>).</summary>
/// <param name="services">The services.</param>
public sealed class VideoStartupTask(IServiceProvider services) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Runtime;

    /// <inheritdoc />
    public string Name => "Video";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct)
    {
        Watchpoint.Video.VideoModule.Start(services);
        return Task.CompletedTask;
    }
}

/// <summary>Stops watching the media gateway before the supervisor stops it.</summary>
/// <param name="services">The services.</param>
public sealed class VideoShutdownTask(IServiceProvider services) : IShutdownTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Runtime;

    /// <inheritdoc />
    public string Name => "Video";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Video.VideoModule.StopAsync(services);
}

/// <summary>The program of the media gateway under the supervisor of the node (HST §7.3): it is started again when it ends, and stopped with the node.</summary>
/// <param name="supervisor">The supervisor.</param>
internal sealed class SupervisedGateway(ISupervisor supervisor) : IGatewayProcess
{
    private ISupervisedProcessHandle? _handle;

    public event Action? Ended;

    public async Task StartAsync(GatewayProgram program, CancellationToken ct)
    {
        _handle = await supervisor.StartAsync(
            new ProcessSpec
            {
                Name = "go2rtc",
                Executable = program.Executable,
                Arguments = program.Arguments,
                WorkingDirectory = program.WorkingDirectory,
                LogCategory = "Watchpoint.Child.Go2rtc",
                OutputFilter = program.HideAddresses,
            },
            ct).ConfigureAwait(false);
        _handle.StateChanged += (_, state) =>
        {
            if (state != SupervisedProcessState.Running)
            {
                Ended?.Invoke();
            }
        };
    }

    public Task RestartAsync(CancellationToken ct) => _handle?.RestartAsync(ct) ?? Task.CompletedTask;
}
