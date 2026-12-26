using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Video.Contracts;

/// <summary>What somebody does with a camera (spec VID §7).</summary>
public enum PtzAction
{
    /// <summary>Moves with a speed until the next word, 1 s at most: <c>pan</c>, <c>tilt</c>, <c>zoom</c>.</summary>
    Move,

    /// <summary>Stands still.</summary>
    Stop,

    /// <summary>Goes to a saved position: <c>preset</c>.</summary>
    Preset,

    /// <summary>Goes to the home position.</summary>
    Home,

    /// <summary>Looks at a point of the picture: <c>x</c>, <c>y</c>, and closer by <c>factor</c>.</summary>
    Centre,

    /// <summary>Looks at a part of the picture: <c>x</c>, <c>y</c>, <c>width</c>, <c>height</c>.</summary>
    Area,

    /// <summary>Focuses nearer or farther: <c>speed</c>.</summary>
    Focus,

    /// <summary>Opens or closes the iris: <c>speed</c>.</summary>
    Iris,

    /// <summary>Lets go: the next one need not wait.</summary>
    Release,
}

/// <summary>An operation, as a request or as a message of the PTZ connection.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Pan">−1 (left) to 1.</param>
/// <param name="Tilt">−1 (down) to 1.</param>
/// <param name="Zoom">−1 (out) to 1.</param>
/// <param name="Preset">The id of a saved position.</param>
/// <param name="X">0 (left) to 1 in the picture.</param>
/// <param name="Y">0 (top) to 1 in the picture.</param>
/// <param name="Width">0 to 1.</param>
/// <param name="Height">0 to 1.</param>
/// <param name="Factor">How much closer, 0.1 to 10.</param>
/// <param name="Speed">−1 to 1.</param>
public sealed record PtzRequest(PtzAction Action, double? Pan = null, double? Tilt = null, double? Zoom = null, string? Preset = null, double? X = null, double? Y = null,
    double? Width = null, double? Height = null, double? Factor = null, double? Speed = null)
{
    private const int MaxPreset = 100;

    /// <summary>The operation for the camera.</summary>
    /// <returns>The operation, or which value is wrong; <see cref="PtzAction.Release"/> has none.</returns>
    public Result<PtzOperation> ToOperation()
    {
        List<FieldError> wrong = [];
        PtzOperation? operation = Action switch
        {
            PtzAction.Move => new PtzOperation.ContinuousMove(Within(Pan ?? 0, -1, 1, "/pan"), Within(Tilt ?? 0, -1, 1, "/tilt"), Within(Zoom ?? 0, -1, 1, "/zoom"), TimeSpan.FromSeconds(1)),
            PtzAction.Stop => new PtzOperation.Stop(),
            PtzAction.Preset => new PtzOperation.GotoPreset(Preset is { Length: > 0 and <= MaxPreset } ? Preset : Wrong("/preset", string.Empty)),
            PtzAction.Home => new PtzOperation.Home(),
            PtzAction.Centre => new PtzOperation.ClickToCentre(Within(X, 0, 1, "/x"), Within(Y, 0, 1, "/y"), Factor is { } factor ? Within(factor, 0.1, 10, "/factor") : null),
            PtzAction.Area => new PtzOperation.AreaZoom(Within(X, 0, 1, "/x"), Within(Y, 0, 1, "/y"), Within(Width, 0, 1, "/width"), Within(Height, 0, 1, "/height")),
            PtzAction.Focus => new PtzOperation.Focus(Within(Speed, -1, 1, "/speed")),
            PtzAction.Iris => new PtzOperation.Iris(Within(Speed, -1, 1, "/speed")),
            _ => Wrong<PtzOperation?>("/action", null),
        };
        return operation is null || wrong.Count > 0 ? CommonErrors.ValidationFailed(wrong) : operation;

        // A NaN is within nothing.
        double Within(double? value, double min, double max, string path) => value is { } v && v >= min && v <= max ? v : Wrong(path, 0d);

        T Wrong<T>(string path, T instead)
        {
            wrong.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange));
            return instead;
        }
    }
}
