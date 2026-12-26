namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>Where a camera looks.</summary>
/// <param name="Pan">Degrees to the right, −180 to 180.</param>
/// <param name="Tilt">Degrees upwards, −45 to 45.</param>
/// <param name="Zoom">1 to 10.</param>
public readonly record struct CameraView(double Pan, double Tilt, double Zoom)
{
    /// <summary>The width of the picture in degrees, without zoom.</summary>
    public const double WidestAngle = 60;

    /// <summary>Gets the position of a camera that was never moved.</summary>
    public static CameraView Home { get; } = new(0, 0, 1);

    /// <summary>Gets the width of the picture in degrees.</summary>
    public double Angle => WidestAngle / Zoom;

    /// <summary>Brings the numbers into their ranges; a camera can turn all the way round.</summary>
    /// <returns>The view.</returns>
    public CameraView Normalized() => new(((((Pan + 180) % 360) + 360) % 360) - 180, Math.Clamp(Tilt, -45, 45), Math.Clamp(Zoom, 1, 10));
}

/// <summary>The position of a camera over time: a move goes on until it is changed or its limit is over.</summary>
public sealed class CameraMotion
{
    private const double DegreesPerSecond = 60;
    private readonly Lock _lock = new();
    private CameraView _from = CameraView.Home;
    private DateTimeOffset _since;
    private DateTimeOffset _until;
    private (double Pan, double Tilt, double Zoom) _speed;

    /// <summary>The view at a time.</summary>
    /// <param name="now">The time.</param>
    /// <returns>The view.</returns>
    public CameraView At(DateTimeOffset now)
    {
        lock (_lock)
        {
            return ViewAt(now);
        }
    }

    /// <summary>Whether the camera moves.</summary>
    /// <param name="now">The time.</param>
    /// <returns>Whether it does.</returns>
    public bool IsMoving(DateTimeOffset now)
    {
        lock (_lock)
        {
            return now < _until;
        }
    }

    /// <summary>Moves with a speed for at most a time.</summary>
    /// <param name="pan">−1 to 1.</param>
    /// <param name="tilt">−1 to 1.</param>
    /// <param name="zoom">−1 to 1; 1 doubles the zoom every second.</param>
    /// <param name="limit">The camera stops by itself after this time.</param>
    /// <param name="now">The time.</param>
    public void Move(double pan, double tilt, double zoom, TimeSpan limit, DateTimeOffset now)
    {
        lock (_lock)
        {
            _from = ViewAt(now);
            _since = now;
            _until = now + limit;
            _speed = (Math.Clamp(pan, -1, 1), Math.Clamp(tilt, -1, 1), Math.Clamp(zoom, -1, 1));
        }
    }

    /// <summary>Stands still.</summary>
    /// <param name="now">The time.</param>
    public void Stop(DateTimeOffset now) => Move(0, 0, 0, TimeSpan.Zero, now);

    /// <summary>Looks somewhere else, at once.</summary>
    /// <param name="change">Gets the current view and gives the next.</param>
    /// <param name="now">The time.</param>
    public void Go(Func<CameraView, CameraView> change, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_lock)
        {
            _from = change(ViewAt(now)).Normalized();
            _since = _until = now;
        }
    }

    private CameraView ViewAt(DateTimeOffset now)
    {
        var seconds = Math.Max(0, ((now < _until ? now : _until) - _since).TotalSeconds);
        return new CameraView(
            _from.Pan + (_speed.Pan * DegreesPerSecond / _from.Zoom * seconds),
            _from.Tilt + (_speed.Tilt * DegreesPerSecond / _from.Zoom * seconds),
            _from.Zoom * Math.Pow(2, _speed.Zoom * seconds)).Normalized();
    }
}
