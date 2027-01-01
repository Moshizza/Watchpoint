using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Logging;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>What of an answer of a connector reaches a person (VID §5).</summary>
public sealed class CamerasTests
{
    [Theory]
    [InlineData(VideoProviderErrors.Offline, VideoProviderErrors.Offline)]
    [InlineData(VideoProviderErrors.Unsupported, VideoProviderErrors.Unsupported)]
    [InlineData(IntegrationErrors.ConnectionNotRunning, VideoProviderErrors.Offline)]
    [InlineData(IntegrationErrors.ConnectionNotFound, VideoProviderErrors.Offline)]
    [InlineData("vendor.login_failed", VideoProviderErrors.SourceFailed)]
    public void VID_U_008_An_answer_that_nobody_can_read_is_a_failed_source(string said, string shown)
    {
        using var logs = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var cameras = new Cameras(null!, null!, null!, loggers.CreateLogger<Cameras>());

        var error = cameras.Shown(TestIds.Device(1), Error.Unavailable(said, ("url", "rtsp://u:S3cret@10.0.0.5")));

        error.Code.Value.ShouldBe(shown);
        if (said != shown)
        {
            error.ToString().ShouldNotContain("S3cret");
            logs.WithEventId(3311).ShouldHaveSingleItem().RenderedMessage.ShouldNotContain("S3cret");
        }
    }

    [Fact]
    public void VID_U_143_A_refused_password_is_shown_with_the_time_of_the_next_try()
    {
        var error = new Cameras(null!, null!, null!, NullLogger<Cameras>.Instance).Shown(TestIds.Device(1), VideoProviderErrors.SignInRefusedError(TimeSpan.FromSeconds(61)));

        (error.Code.Value, error.Args["minutes"]).ShouldBe((VideoProviderErrors.SignInRefused, 2));
    }
}
