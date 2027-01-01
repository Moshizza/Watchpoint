namespace Watchpoint.Integration.Cameras.Auth;

/// <summary>For whom a request shows the password.</summary>
internal enum SignIn
{
    /// <summary>It does not show one.</summary>
    None,

    /// <summary>A person, or the events: not while the camera refuses it.</summary>
    Person,

    /// <summary>The supervision of the camera: after a refusal it tries again, when it is time.</summary>
    Supervision,

    /// <summary>The end of a move that the camera had accepted: it goes out in any case, or the camera would go on turning.</summary>
    Stop,
}

/// <summary>
/// Keeps a wrong password from locking a camera. Every request that shows the password needs a pass: after a refusal there is none before
/// 2, 4, 8 … 60 minutes have passed, and then for the supervision of the camera alone, one at a time. A camera locks its user after a few
/// refusals, often also for those who know the right password.
/// </summary>
internal sealed class AccessGuard(TimeProvider time)
{
    /// <summary>The wait after the first refusal.</summary>
    public static readonly TimeSpan First = TimeSpan.FromMinutes(2);

    /// <summary>The longest wait.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(60);

    private readonly Lock _lock = new();
    private int _refusals;
    private int _age;
    private bool _good;
    private CameraFailure _why;
    private DateTimeOffset _until;
    private TaskCompletionSource? _turn;

    /// <summary>Gets why nobody gets a pass but the supervision, and when it tries again; <see langword="null"/> while the camera has not refused the password.</summary>
    public CameraException? Refusal
    {
        get
        {
            lock (_lock)
            {
                return _refusals == 0 ? null : new CameraException(_why) { NextTry = _until };
            }
        }
    }

    /// <summary>Gets a value indicating whether the supervision has to find out if the camera takes the password by now.</summary>
    public bool Due
    {
        get
        {
            lock (_lock)
            {
                return _refusals > 0 && time.GetUtcNow() >= _until;
            }
        }
    }

    /// <summary>Gives a pass for one request. Until the camera has taken the password once, the others wait for the first.</summary>
    /// <exception cref="CameraException">The camera has refused the password; nothing may be sent.</exception>
    public async ValueTask<Pass> EnterAsync(SignIn who, CancellationToken ct)
    {
        while (true)
        {
            Task turn;
            lock (_lock)
            {
                if (who == SignIn.Stop || _good)
                {
                    return new Pass(this, _age, hasTurn: false, counts: _refusals == 0);
                }

                if (_refusals > 0 && (who != SignIn.Supervision || _turn is not null || time.GetUtcNow() < _until))
                {
                    throw new CameraException(_why) { NextTry = _until };
                }

                if (_turn is null)
                {
                    _turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new Pass(this, _age, hasTurn: true, counts: true);
                }

                turn = _turn.Task;
            }

            await turn.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The right to show the password once. Without a word about the answer it says nothing about the password.</summary>
    internal sealed class Pass(AccessGuard guard, int age, bool hasTurn, bool counts) : IDisposable
    {
        private bool _hasTurn = hasTurn;

        /// <summary>The camera refused it, or wants it in clear.</summary>
        public void Refused(CameraFailure why)
        {
            lock (guard._lock)
            {
                // Of several requests that were under way, the first refusal counts.
                if (!counts || age != guard._age)
                {
                    return;
                }

                var wait = First * Math.Pow(2, Math.Min(guard._refusals, 10));
                guard._refusals++;
                guard._age++;
                (guard._good, guard._why, guard._until) = (false, why, guard.Now + (wait < Longest ? wait : Longest));
            }
        }

        /// <summary>The camera took it.</summary>
        public void Accepted()
        {
            lock (guard._lock)
            {
                if (age == guard._age)
                {
                    (guard._good, guard._refusals) = (true, 0);
                }
            }
        }

        public void Dispose()
        {
            if (!_hasTurn)
            {
                return;
            }

            _hasTurn = false;
            TaskCompletionSource? turn;
            lock (guard._lock)
            {
                (turn, guard._turn) = (guard._turn, null);
            }

            turn?.SetResult();
        }
    }

    private DateTimeOffset Now => time.GetUtcNow();
}
