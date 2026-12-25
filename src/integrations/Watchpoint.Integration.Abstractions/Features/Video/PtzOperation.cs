using System.Diagnostics.CodeAnalysis;

namespace Watchpoint.Integration.Abstractions.Features.Video;

/// <summary>What a camera is asked to do (spec VID §5). Directions are from the viewer: right, up and closer are positive.</summary>
public abstract record PtzOperation
{
    private PtzOperation()
    {
    }

    /// <summary>Moves until the next operation.</summary>
    /// <param name="Pan">The speed to the right, −1 to 1.</param>
    /// <param name="Tilt">The speed upwards, −1 to 1.</param>
    /// <param name="Zoom">The speed of zooming in, −1 to 1.</param>
    /// <param name="Limit">
    /// The camera must stand still after this time without another operation, also when nobody can tell it to stop any more: a connector gives the limit to the
    /// camera (e.g. the time-out of an ONVIF continuous move). Where the protocol has no such limit, it stops the camera itself. The node sends a
    /// <see cref="Stop"/> as well.
    /// </param>
    public sealed record ContinuousMove(double Pan, double Tilt, double Zoom, TimeSpan Limit) : PtzOperation;

    /// <summary>Ends a move.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec VID §5.")]
    public sealed record Stop : PtzOperation;

    /// <summary>Goes to a preset position.</summary>
    /// <param name="PresetId">The preset.</param>
    public sealed record GotoPreset(string PresetId) : PtzOperation;

    /// <summary>Goes to the home position.</summary>
    public sealed record Home : PtzOperation;

    /// <summary>Moves a point of the picture to its middle.</summary>
    /// <param name="X">From the left, 0 to 1.</param>
    /// <param name="Y">From the top, 0 to 1.</param>
    /// <param name="ZoomFactor">How much closer, if at all.</param>
    public sealed record ClickToCentre(double X, double Y, double? ZoomFactor) : PtzOperation;

    /// <summary>Fills the picture with a part of it.</summary>
    /// <param name="X">The left edge, 0 to 1.</param>
    /// <param name="Y">The top edge, 0 to 1.</param>
    /// <param name="Width">The width, 0 to 1.</param>
    /// <param name="Height">The height, 0 to 1.</param>
    public sealed record AreaZoom(double X, double Y, double Width, double Height) : PtzOperation;

    /// <summary>Changes the focus until the next operation.</summary>
    /// <param name="Speed">The speed; positive is farther, −1 to 1.</param>
    public sealed record Focus(double Speed) : PtzOperation;

    /// <summary>Changes the iris until the next operation.</summary>
    /// <param name="Speed">The speed; positive opens, −1 to 1.</param>
    public sealed record Iris(double Speed) : PtzOperation;
}

/// <summary>A preset position.</summary>
/// <param name="Id">The id in the camera.</param>
/// <param name="Name">The name in the camera.</param>
public sealed record PtzPreset(string Id, string Name);
