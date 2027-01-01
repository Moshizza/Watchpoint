using System.Net.Http.Headers;
using System.Text;

namespace Watchpoint.Integration.Cameras.Auth;

/// <summary>
/// What a camera wants to see before it answers, for one of its services (SOAP and pictures, or RTSP): learned from its first refusal
/// and used from then on. The password goes out as a digest; in clear (Basic) only over TLS or when the settings allow it.
/// </summary>
internal sealed class Authenticator(CameraCredentials? credentials, bool allowBasic)
{
    private readonly Lock _lock = new();
    private DigestChallenge? _digest;
    private bool _basic;

    /// <summary>Whether the camera has asked for authentication by a header.</summary>
    public bool Learned
    {
        get
        {
            lock (_lock)
            {
                return _digest is not null || _basic;
            }
        }
    }

    /// <summary>The header for a request, or <see langword="null"/> while the camera has not asked for one.</summary>
    public AuthenticationHeaderValue? Header(string method, string uri)
    {
        lock (_lock)
        {
            if (credentials is null)
            {
                return null;
            }

            if (_digest is not null)
            {
                return new AuthenticationHeaderValue("Digest", _digest.Answer(credentials, method, uri));
            }

            return _basic
                ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.User}:{credentials.Password}")))
                : null;
        }
    }

    /// <summary>Takes in a refusal (401).</summary>
    /// <param name="offered">What the camera offers.</param>
    /// <param name="again">Whether the refused request answered a challenge that this request got. One that answered an older challenge says
    /// nothing about the password: many cameras take a nonce for a short time only, and few say that it was too old.</param>
    /// <param name="encrypted">Whether the connection is encrypted.</param>
    /// <returns>When it returns, the request is sent once more with a new header.</returns>
    /// <exception cref="CameraException">The user or the password is wrong, or there is no way to send them.</exception>
    public void Refused(IEnumerable<AuthenticationHeaderValue> offered, bool again, bool encrypted)
    {
        var offers = offered.ToList();
        var digest = DigestChallenge.Choose(offers);
        lock (_lock)
        {
            if (again || credentials is not { Usable: true })
            {
                (_digest, _basic) = (null, false);
                throw new CameraException(CameraFailure.Refused);
            }

            if (digest is not null)
            {
                (_digest, _basic) = (digest, false);
                return;
            }

            if (offers.Any(o => o.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)))
            {
                (_digest, _basic) = (null, encrypted || allowBasic);
                if (!_basic)
                {
                    throw new CameraException(CameraFailure.ClearPasswordOnly);
                }

                return;
            }

            throw new CameraException(CameraFailure.Refused);
        }
    }
}
