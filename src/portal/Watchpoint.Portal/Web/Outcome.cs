namespace Watchpoint.Portal.Web;

/// <summary>A refusal: the HTTP status and a code that the user interface translates (spec LPT §15).</summary>
internal sealed record Problem(int Status, string Code)
{
    /// <summary>What is wrong in which line, for a request with many.</summary>
    public IReadOnlyList<LineError>? Lines { get; init; }

    public IResult ToResult()
    {
        var extensions = new Dictionary<string, object?> { ["code"] = Code };
        if (Lines is not null)
        {
            extensions["lines"] = Lines;
        }

        return Results.Problem(statusCode: Status, extensions: extensions);
    }
}

/// <summary><paramref name="What"/> names the field that is wrong.</summary>
internal sealed record LineError(int Line, string What);

/// <summary>Nothing to return.</summary>
internal readonly record struct None;

/// <summary>A value or a refusal.</summary>
internal readonly record struct Outcome<T>(T? Value, Problem? Problem)
{
    public static implicit operator Outcome<T>(T value) => new(value, null);

    public static implicit operator Outcome<T>(Problem problem) => new(default, problem);

    public IResult ToResult(Func<T, IResult>? success = null) => Problem?.ToResult()
        ?? success?.Invoke(Value!) ?? (Value is None ? Results.NoContent() : Results.Ok(Value));
}

internal static class Problems
{
    public static readonly Problem SignInRefused = new(StatusCodes.Status401Unauthorized, "portal.signIn.refused");
    public static readonly Problem SecondFactorNotOpen = new(StatusCodes.Status409Conflict, "portal.secondFactor.not_open");
    public static readonly Problem CodeWrong = new(StatusCodes.Status400BadRequest, "portal.secondFactor.code_wrong");
    public static readonly Problem LinkInvalid = new(StatusCodes.Status400BadRequest, "portal.password.link_invalid");
    public static readonly Problem PasswordWeak = new(StatusCodes.Status400BadRequest, "portal.password.too_weak");
    public static readonly Problem NotFound = new(StatusCodes.Status404NotFound, "portal.not_found");
    public static readonly Problem Invalid = new(StatusCodes.Status400BadRequest, "portal.invalid");
    public static readonly Problem Conflict = new(StatusCodes.Status409Conflict, "portal.conflict");
    public static readonly Problem CsvInvalid = new(StatusCodes.Status400BadRequest, "portal.order.csv_invalid");
    public static readonly Problem OrderInvalid = new(StatusCodes.Status400BadRequest, "portal.order.invalid");
    public static readonly Problem RequestInvalid = new(StatusCodes.Status400BadRequest, "portal.request.invalid");
    public static readonly Problem RequestRefused = new(StatusCodes.Status422UnprocessableEntity, "portal.request.refused");
    public static readonly Problem TooManyRequests = new(StatusCodes.Status429TooManyRequests, "portal.request.too_many");
    public static readonly Problem Forbidden = new(StatusCodes.Status403Forbidden, "portal.forbidden");
    public static readonly Problem RequestWaiting = new(StatusCodes.Status409Conflict, "portal.request.waiting");
    public static readonly Problem LinesInvalid = new(StatusCodes.Status400BadRequest, "portal.request.lines_invalid");
    public static readonly Problem OwnOrder = new(StatusCodes.Status409Conflict, "portal.request.own_order");
    public static readonly Problem KeyNotConfirmed = new(StatusCodes.Status409Conflict, "portal.request.key_not_confirmed");
    public static readonly Problem ModelsDiffer = new(StatusCodes.Status400BadRequest, "portal.request.models_differ");
    public static readonly Problem TermOver = new(StatusCodes.Status400BadRequest, "portal.request.term_over");
    public static readonly Problem SignerUnavailable = new(StatusCodes.Status503ServiceUnavailable, "portal.signer.unavailable");
    public static readonly Problem SignerRefused = new(StatusCodes.Status502BadGateway, "portal.signer.refused");
    public static readonly Problem LicenceNotVerified = new(StatusCodes.Status502BadGateway, "portal.signer.not_verified");
    public static readonly Problem CheckInInvalid = new(StatusCodes.Status400BadRequest, "portal.checkIn.invalid");
    public static readonly Problem CheckInClock = new(StatusCodes.Status400BadRequest, "portal.checkIn.clock");
    public static readonly Problem CheckInUnavailable = new(StatusCodes.Status503ServiceUnavailable, "portal.checkIn.unavailable");
    public static readonly Problem CheckInRefused = new(StatusCodes.Status422UnprocessableEntity, "portal.checkIn.refused");
    public static readonly Problem PushUnavailable = new(StatusCodes.Status503ServiceUnavailable, "portal.push.unavailable");
    public static readonly Problem PushNoLicence = new(StatusCodes.Status409Conflict, "portal.push.no_licence");
    public static readonly Problem Csrf = new(StatusCodes.Status400BadRequest, "portal.csrf");
    public static readonly Problem UserNotCreated = new(StatusCodes.Status409Conflict, "portal.user.not_created");
    public static readonly Problem TooManyLinks = new(StatusCodes.Status429TooManyRequests, "portal.user.too_many_links");
    public static readonly Problem RoleNotAllowed = new(StatusCodes.Status400BadRequest, "portal.role.not_allowed");
    public static readonly Problem OwnAccount = new(StatusCodes.Status409Conflict, "portal.user.own_account");
    public static readonly Problem LastAdministrator = new(StatusCodes.Status409Conflict, "portal.role.last_administrator");
    public static readonly Problem ReferenceInUse = new(StatusCodes.Status409Conflict, "portal.organisation.reference_in_use");
}
