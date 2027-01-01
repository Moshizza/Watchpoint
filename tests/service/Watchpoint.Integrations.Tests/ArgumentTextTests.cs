using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Internal.Ptz;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Integrations.Tests;

/// <summary>A time among the arguments of an error or a message keeps its form wherever arguments become text (K §5.4).</summary>
public sealed class ArgumentTextTests
{
    private const string Text = "2026-03-04T05:06:07.089Z";
    private static readonly DateTimeOffset _time = new(2026, 3, 4, 6, 6, 7, 89, TimeSpan.FromHours(1));
    private static readonly Error _error = Error.Conflict("video.ptz.locked", ("by", "Alice"), ("until", _time));

    [Fact]
    public void IRT_U_201_A_time_in_an_error_or_a_message_arrives_as_an_ISO_time_from_another_node_and_over_REST()
    {
        PtzAnswer.Read(PtzAnswer.Write(_error)).Error.Args["until"].ShouldBe(Text, "the lock of a camera");
        StoreAnswer.Read(StoreAnswer.Write(_error)).Error.Args["until"].ShouldBe(Text, "a file of a connector");
        VideoCalls.PictureOf(VideoCalls.Refuse(_error)).Error.Args["until"].ShouldBe(Text, "a call for video");

        var message = Message.Of("irt.connection.waiting", ("until", _time));
        MessageDto.Of(message).Args["until"].ShouldBe(Text, "the API");
        ConnectionColumns.ParseReason(ConnectionColumns.ReasonJson(message))!.Args["until"].ShouldBe(Text, "the stored reason");
    }
}
