namespace Watchpoint.Integration.Cameras;

/// <summary>Why a request to a camera failed.</summary>
internal enum CameraFailure
{
    /// <summary>No connection.</summary>
    Unreachable,

    /// <summary>No answer in time.</summary>
    Timeout,

    /// <summary>The camera refuses the user or the password.</summary>
    Refused,

    /// <summary>The camera takes the password in clear only, and the settings do not allow that.</summary>
    ClearPasswordOnly,

    /// <summary>The certificate of the camera is not trusted, or there is no TLS.</summary>
    Tls,

    /// <summary>The camera does not know the request.</summary>
    NotSupported,

    /// <summary>The answer is not what the protocol says, or too large.</summary>
    BadAnswer,

    /// <summary>The camera answers that it cannot do it.</summary>
    Fault,
}

/// <summary>
/// A request to a camera that failed. The text is made here: nothing of what the camera wrote is in it but a code of letters and
/// digits, and never an address with a user or a password.
/// </summary>
internal sealed class CameraException : Exception
{
    private const int MaxCode = 64;

    public CameraException(CameraFailure failure, string? code = null, Exception? inner = null)
        : base(Clean(code) is { } clean ? $"{failure} ({clean})" : failure.ToString(), inner)
    {
        Failure = failure;
        Code = Clean(code);
    }

    /// <summary>Gets why it failed.</summary>
    public CameraFailure Failure { get; }

    /// <summary>Gets the code of the camera, e.g. <c>ActionNotSupported</c> or <c>404</c>.</summary>
    public string? Code { get; }

    /// <summary>Gets when the password is tried again, if it was refused before and this request was not sent at all.</summary>
    public DateTimeOffset? NextTry { get; init; }

    /// <summary>Whether the camera is there: it answered, whatever it said.</summary>
    public bool Answered => Failure is not (CameraFailure.Unreachable or CameraFailure.Timeout or CameraFailure.Tls);

    private static string? Clean(string? code)
    {
        var clean = code is null ? string.Empty : new string([.. code.Where(char.IsAsciiLetterOrDigit).Take(MaxCode)]);
        return clean.Length == 0 ? null : clean;
    }
}
