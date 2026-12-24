namespace Watchpoint.Integration.Ping.Checks;

/// <summary>The raw result of one check round of a target (spec C-PING §6.3).</summary>
/// <param name="Success">Whether the check succeeded (≥ 1 echo reply, connected, or expected HTTP status).</param>
/// <param name="TimeMs">The measured time in ms: median RTT (icmp), connect time (tcp) or response time (http).</param>
/// <param name="LossPercent">The packet loss in % (icmp only).</param>
/// <param name="StatusCode">The HTTP status code (http only).</param>
/// <param name="ContentMatched">Whether the body matched <c>contentMatch</c> (http with a match only).</param>
/// <param name="CertificateDays">Whole days until the server certificate expires (https only, when known).</param>
/// <param name="Error">A short, non-secret error code (<c>dns</c>, <c>timeout</c>, <c>refused</c>, <c>status</c>, <c>tls</c>, …).</param>
/// <param name="ElapsedMs">How long the round took in ms.</param>
internal sealed record CheckResult(bool Success, double? TimeMs, double? LossPercent, int? StatusCode, bool? ContentMatched,
    int? CertificateDays, string? Error, double ElapsedMs)
{
    /// <summary>The size and beginning of what was received, only while the protocol trace is on (never reported).</summary>
    public string? Excerpt { get; init; }

    /// <summary>The error of a check that failed unexpectedly (an exception, e.g. an invalid TLS pin).</summary>
    public const string InternalError = "error";

    /// <summary>Creates a failed result.</summary>
    public static CheckResult Failed(string error, double elapsedMs, double? lossPercent = null) =>
        new(false, null, lossPercent, null, null, null, error, elapsedMs);
}

/// <summary>Runs one check round of a target.</summary>
internal interface ITargetCheck
{
    /// <summary>Runs one round.</summary>
    ValueTask<CheckResult> RunAsync(PingTarget target, CancellationToken ct);
}
