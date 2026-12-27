using System.Globalization;

namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>What a simulated camera can do follows from its number, so that every site has some of each kind.</summary>
public static class CameraFeatures
{
    /// <summary>Whether a camera can move: those with an odd number.</summary>
    /// <param name="nativeId">The camera, e.g. <c>cam-0003</c>.</param>
    /// <returns>Whether it can.</returns>
    public static bool CanMove(string nativeId) => NumberOf(nativeId) % 2 == 1;

    /// <summary>Whether a camera is recorded: all but every third.</summary>
    /// <param name="nativeId">The camera.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsRecorded(string nativeId) => NumberOf(nativeId) % 3 != 0;

    /// <summary>Whether the system gives a picture of a camera: not of every fourth, as some systems do not.</summary>
    /// <param name="nativeId">The camera.</param>
    /// <returns>Whether it does.</returns>
    public static bool GivesPicture(string nativeId) => NumberOf(nativeId) % 4 != 0;

    private static int NumberOf(string nativeId)
    {
        ArgumentNullException.ThrowIfNull(nativeId);
        return int.TryParse(nativeId.AsSpan(nativeId.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
