namespace Watchpoint.Integration.Cameras.Auth;

/// <summary>
/// Keeps a wrong password from locking a camera: after a refusal nobody sends it again before 2, 4, 8 … 60 minutes have passed, and
/// then the supervision of the camera alone, once. A camera locks its user after a few refusals, often also for those who know the
/// right password.
/// </summary>
internal sealed class AccessGuard(TimeProvider time)
{
    /// <summary>The wait after the first refusal.</summary>
    public static readonly TimeSpan First = TimeSpan.FromMinutes(2);

    /// <summary>The longest wait.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(60);

    private readonly Lock _lock = new();
    private int _refusals;
    private DateTimeOffset _until;

    /// <summary>Whether the camera refused the password, and has not taken it since.</summary>
    public bool Closed
    {
        get
        {
            lock (_lock)
            {
                return _refusals > 0;
            }
        }
    }

    /// <summary>Whether the supervision may try the password now.</summary>
    public bool MayTry()
    {
        lock (_lock)
        {
            return _refusals == 0 || time.GetUtcNow() >= _until;
        }
    }

    /// <summary>The camera refused it.</summary>
    public void Refused()
    {
        lock (_lock)
        {
            var wait = First * Math.Pow(2, Math.Min(_refusals, 10));
            _refusals++;
            _until = time.GetUtcNow() + (wait < Longest ? wait : Longest);
        }
    }

    /// <summary>The camera took it.</summary>
    public void Accepted()
    {
        lock (_lock)
        {
            _refusals = 0;
        }
    }
}
