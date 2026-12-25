using Watchpoint.Hosting;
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

        Watchpoint.Video.VideoModule.AddWatchpointVideo(services, settings, context.Node.Node.Name);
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
