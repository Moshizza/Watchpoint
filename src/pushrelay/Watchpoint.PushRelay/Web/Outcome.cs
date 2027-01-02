namespace Watchpoint.PushRelay.Web;

/// <summary>A refusal: the HTTP status and a code that the node knows (spec PSH §3.5).</summary>
internal sealed record Problem(int Status, string Code)
{
    public IResult ToResult() => Results.Problem(statusCode: Status, extensions: new Dictionary<string, object?> { ["code"] = Code });
}

/// <summary>Nothing to return.</summary>
internal readonly record struct None;

/// <summary>A value or a refusal.</summary>
internal readonly record struct Outcome<T>(T? Value, Problem? Problem)
{
    public static implicit operator Outcome<T>(T value) => new(value, null);

    public static implicit operator Outcome<T>(Problem problem) => new(default, problem);

    public IResult ToResult() => Problem?.ToResult() ?? (Value is None ? Results.NoContent() : Results.Ok(Value));
}

internal static class Problems
{
    public static readonly Problem Invalid = new(StatusCodes.Status400BadRequest, "relay.invalid");
    public static readonly Problem CodeRefused = new(StatusCodes.Status422UnprocessableEntity, "relay.code.refused");
    public static readonly Problem SignatureRefused = new(StatusCodes.Status401Unauthorized, "relay.signature.refused");
    public static readonly Problem SignatureClock = new(StatusCodes.Status401Unauthorized, "relay.signature.clock");
    public static readonly Problem SiteDisabled = new(StatusCodes.Status403Forbidden, "relay.site.disabled");
    public static readonly Problem LicenceRevoked = new(StatusCodes.Status403Forbidden, "relay.licence.revoked");
    public static readonly Problem TooManyTokens = new(StatusCodes.Status409Conflict, "relay.token.too_many");
    public static readonly Problem TooLong = new(StatusCodes.Status413PayloadTooLarge, "relay.too_long");
    public static readonly Problem TooManyRequests = new(StatusCodes.Status429TooManyRequests, "relay.too_many_requests");
}
