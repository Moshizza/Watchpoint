using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Accounts;

/// <summary>
/// IDN endpoints (spec IDN §7.2) on the framework. They live in the API project because the API depends on IDN (token
/// validation): sign-in, refresh, sign-out, change password, me, MFA verification and enrolment (TOTP), step-up and sessions;
/// users in <see cref="UserEndpoints"/>. The self-service MFA endpoints come with their IDN task.
/// </summary>
internal static class AuthEndpoints
{
    public const string UsersView = "config.users.view";

    public const string SessionsView = "admin.sessions.view";

    public const string SessionsManage = "admin.sessions.manage";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/v1/auth").WithTags("Auth");
        auth.MapPost("/sign-in", SignInAsync).AllowAnonymous().Produces<SignInAnswer>().WithName("Auth_SignIn").WithSummary("Sign in with login and password");
        auth.MapPost("/refresh", RefreshAsync).AllowAnonymous().Produces<TokensDto>().WithName("Auth_RefreshTokens").WithSummary("Exchange a refresh token for a new pair");
        auth.MapPost("/sign-out", SignOutAsync).RequireAuthentication().Produces(StatusCodes.Status204NoContent).WithName("Auth_SignOut").WithSummary("Revoke the current session");
        auth.MapPost("/change-password", ChangePasswordAsync).AllowAnonymous().Produces<SignInAnswer>().Produces(StatusCodes.Status204NoContent).WithName("Auth_ChangePassword")
            .WithSummary("Change the password (access token with current password, or changeToken)");
        auth.MapGet("/me", MeAsync).RequireAuthentication().OperationRead().Produces<MeDto>().WithName("Auth_GetMe").WithSummary("Current user, session and permissions");
        auth.MapPost("/mfa/verify", VerifyMfaAsync).AllowAnonymous().Produces<TokensDto>().WithName("Auth_VerifyMfa").WithSummary("Complete a sign-in with a second factor");
        auth.MapPost("/mfa/enrol/totp", BeginEnrolmentAsync).AllowAnonymous().Produces<TotpEnrolmentDto>().WithName("Auth_BeginTotpEnrolment").WithSummary("Start the TOTP enrolment of a sign-in");
        auth.MapPost("/mfa/enrol/totp/confirm", CompleteEnrolmentAsync).AllowAnonymous().Produces<TotpEnrolledDto>().WithName("Auth_ConfirmTotpEnrolment")
            .WithSummary("Confirm the TOTP enrolment → tokens and recovery codes");

        auth.MapPost("/step-up", StepUpAsync).RequireAuthentication().Produces<StepUpDto>().WithName("Auth_StepUp").WithSummary("Step-up proof for a critical command (one factor)");
        auth.MapPost("/step-up/webauthn/options", BeginStepUpWebAuthnAsync).RequireAuthentication().Produces<WebAuthnOptionsDto>().WithName("Auth_BeginStepUpWebAuthn")
            .WithSummary("WebAuthn assertion options for a step-up");

        auth.MapPost("/unlock", UnlockAsync).RequireAuthentication().WithName("Auth_Unlock").WithSummary("The person of the session is at its locked screen: gives no token").Produces<UnlockedDto>();

        var sessions = endpoints.MapGroup("/api/v1/sessions").WithTags("Sessions");
        sessions.MapGet("/", ListSessionsAsync).RequireAuthentication().Produces<PageDto<SessionDto>>().WithName("Sessions_ListSessions").WithSummary("Active sessions (own; others with admin.sessions.view)");
        sessions.MapDelete("/{id:guid}", RevokeSessionAsync).RequireAuthentication().Produces(StatusCodes.Status204NoContent).WithName("Sessions_RevokeSession")
            .WithSummary("Revoke a session (own; others with admin.sessions.manage)");

        UserEndpoints.Map(endpoints);
        ExternalSignInEndpoints.Map(endpoints);
    }

    /// <summary>The answer of <c>unlock</c>.</summary>
    /// <param name="Unlocked">Whether the screen may open.</param>
    /// <param name="Next">What is still needed: <c>totp</c>, or null.</param>
    internal sealed record UnlockedDto(bool Unlocked, string? Next);

    /// <summary>What a sign-in answers: the tokens, or the <c>next</c> step of the person (spec IDN §7.1).</summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "next")]
    [JsonDerivedType(typeof(TokensDto))]
    [JsonDerivedType(typeof(SecondFactorStepDto), "mfa")]
    [JsonDerivedType(typeof(ChangePasswordStepDto), "changePassword")]
    [JsonDerivedType(typeof(EnrolmentStepDto), "mfaEnrolment")]
    internal abstract record SignInAnswer;

    internal sealed record SecondFactorStepDto(string MfaToken, IReadOnlyList<string> Methods) : SignInAnswer;

    internal sealed record ChangePasswordStepDto(string ChangeToken) : SignInAnswer;

    internal sealed record EnrolmentStepDto(string EnrolmentToken) : SignInAnswer;

    internal sealed record TotpEnrolmentDto(string Secret, string OtpAuthUri);

    internal sealed record TotpEnrolledDto(TokensDto Tokens, IReadOnlyList<string> RecoveryCodes);

    internal sealed record StepUpDto(string StepUpToken, DateTimeOffset ExpiresAt);

    internal sealed record WebAuthnOptionsDto(System.Text.Json.JsonElement Options, DateTimeOffset ExpiresAt);

    internal sealed record SignInBody(string? Login, string? Password, string? ClientKind, string? ClientInstanceId, string? WorkstationId, string? Side = null,
        string? WorkstationName = null);

    internal sealed record RefreshBody(string? RefreshToken, string? ClientKind, string? ClientInstanceId, string? WorkstationId, string? Side = null);

    internal sealed record ChangePasswordBody(string? Current, string? New, string? ChangeToken);

    internal sealed record UnlockBody(string? Password, string? Totp);

    internal sealed record MfaVerifyBody(string? MfaToken, string? Method, string? ClientKind, string? ClientInstanceId, string? Code, string? Assertion);

    internal sealed record StepUpBody(string? Password, string? Totp, string? Assertion);

    internal sealed record EnrolmentBody(string? EnrolmentToken, string? Code, string? ClientKind, string? ClientInstanceId);

    private static async Task<IResult> SignInAsync(SignInBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var fields = new List<FieldError>();
        Required(body.Login, "/login", fields);
        Required(body.Password, "/password", fields);
        var client = Client(http, body.ClientKind, body.ClientInstanceId, body.WorkstationId, body.Side, fields, body.WorkstationName);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var outcome = await authentication.SignInLocalAsync(new SignInRequest(body.Login!, body.Password!, client!), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(outcome, o => Outcome(o, http));
    }

    private static async Task<IResult> RefreshAsync(RefreshBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var fields = new List<FieldError>();
        var client = Client(http, body.ClientKind, body.ClientInstanceId, body.WorkstationId, body.Side, fields);
        var web = client is { Kind: ClientKind.Web };
        if (!web)
        {
            Required(body.RefreshToken, "/refreshToken", fields);
        }
        else if (body.RefreshToken is not null)
        {
            // The web client never has the token (spec IDN §6.3).
            fields.Add(FieldError.Create("/refreshToken", CommonErrorCodes.ValueNotAllowed));
        }

        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var token = body.RefreshToken;
        if (web && !WebSessionCookies.Read(http, out token, out var refused))
        {
            return HttpResults.Problem(refused);
        }

        var pair = await authentication.RefreshAsync(token!, client!, http.RequestAborted).ConfigureAwait(false);
        if (pair.TryGetValue(out var tokens, out var error))
        {
            return ApiResults.Ok(await TokensAsync(tokens, http).ConfigureAwait(false));
        }

        if (web && error.Kind == ErrorKind.Unauthenticated)
        {
            WebSessionCookies.Clear(http);
        }

        return HttpResults.Problem(error);
    }

    private static async Task<IResult> SignOutAsync(HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var done = await authentication.SignOutAsync(http.CurrentUser().SessionId, http.RequestAborted).ConfigureAwait(false);
        if (done.IsSuccess && http.CurrentUser().ClientKind == ClientKind.Web)
        {
            WebSessionCookies.Clear(http);
        }

        return HttpResults.From(done);
    }

    private static async Task<IResult> ChangePasswordAsync(ChangePasswordBody body, HttpContext http, [FromServices] IAuthenticationService authentication, [FromServices] IUserDirectory users)
    {
        if (string.IsNullOrEmpty(body.New))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/new", CommonErrorCodes.ValueRequired)]));
        }

        if (!string.IsNullOrEmpty(body.ChangeToken))
        {
            var outcome = await authentication.CompletePasswordChangeAsync(body.ChangeToken, body.New, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(outcome, o => Outcome(o, http));
        }

        var user = http.CurrentUser();
        if (!user.IsAuthenticated)
        {
            return HttpResults.Problem(CommonErrors.Unauthenticated());
        }

        if (string.IsNullOrEmpty(body.Current))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/current", CommonErrorCodes.ValueRequired)]));
        }

        return HttpResults.From(await users.ChangeOwnPasswordAsync(user.UserId, body.Current, body.New, user.SessionId, http.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> MeAsync(HttpContext http, [FromServices] ICurrentUserService current)
    {
        var claims = ((Auth.CurrentUser)http.CurrentUser()).Claims!;
        var me = await current.GetAsync(claims, http.RequestAborted).ConfigureAwait(false);
        if (!me.TryGetValue(out var m, out var error))
        {
            return HttpResults.Problem(error);
        }

        return ApiResults.Ok(new MeDto(UserDto.Of(m.User), (await SessionDto.OfAsync([m.Session], http).ConfigureAwait(false))[0], m.Permissions,
            new MfaDto(m.Mfa.TotpEnrolled, m.Mfa.WebAuthnCredentials.Count, m.Mfa.RecoveryCodesRemaining), IdleLockDto.Of(m.User)));
    }

    private static async Task<IResult> VerifyMfaAsync(MfaVerifyBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var fields = new List<FieldError>();
        Required(body.MfaToken, "/mfaToken", fields);
        MfaMethod method = default;
        if (!Enum.TryParse(body.Method, ignoreCase: true, out method) || !Enum.IsDefined(method))
        {
            fields.Add(FieldError.Create("/method", CommonErrorCodes.ValueNotAllowed));
        }

        var client = Client(http, body.ClientKind, body.ClientInstanceId, null, null, fields);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var pair = await authentication.VerifyMfaAsync(new MfaVerification(body.MfaToken!, method, client!, body.Code, body.Assertion), http.RequestAborted).ConfigureAwait(false);
        return pair.TryGetValue(out var tokens, out var error) ? ApiResults.Ok(await TokensAsync(tokens, http).ConfigureAwait(false)) : HttpResults.Problem(error);
    }

    private static async Task<IResult> BeginEnrolmentAsync(EnrolmentBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var fields = new List<FieldError>();
        Required(body.EnrolmentToken, "/enrolmentToken", fields);
        var client = Client(http, body.ClientKind, body.ClientInstanceId, null, null, fields);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var enrolment = await authentication.BeginMfaEnrolmentAsync(body.EnrolmentToken!, client!, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(enrolment, e => ApiResults.Ok(new TotpEnrolmentDto(e.SecretBase32, e.OtpAuthUri.ToString())));
    }

    private static async Task<IResult> CompleteEnrolmentAsync(EnrolmentBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var fields = new List<FieldError>();
        Required(body.EnrolmentToken, "/enrolmentToken", fields);
        Required(body.Code, "/code", fields);
        var client = Client(http, body.ClientKind, body.ClientInstanceId, null, null, fields);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var completed = await authentication.CompleteMfaEnrolmentAsync(body.EnrolmentToken!, body.Code!, client!, http.RequestAborted).ConfigureAwait(false);
        return completed.TryGetValue(out var done, out var error)
            ? ApiResults.Ok(new TotpEnrolledDto(await TokensAsync(done.Tokens, http).ConfigureAwait(false), done.RecoveryCodes.Codes))
            : HttpResults.Problem(error);
    }

    private static async Task<IResult> StepUpAsync(StepUpBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var proof = await authentication.StepUpAsync(http.CurrentUser().SessionId, new StepUpRequest(body.Password, body.Totp, body.Assertion), http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(proof, p => ApiResults.Ok(new StepUpDto(p.StepUpToken, p.ExpiresAt)));
    }

    private static async Task<IResult> UnlockAsync(UnlockBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        if (string.IsNullOrEmpty(body.Password))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/password", CommonErrorCodes.ValueRequired)]));
        }

        var outcome = await authentication.UnlockAsync(http.CurrentUser().SessionId, new UnlockRequest(body.Password, string.IsNullOrEmpty(body.Totp) ? null : body.Totp), http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(outcome, o => ApiResults.Ok(new UnlockedDto(o == UnlockOutcome.Unlocked, o == UnlockOutcome.SecondFactorRequired ? "totp" : null)));
    }

    private static async Task<IResult> BeginStepUpWebAuthnAsync(HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var ceremony = await authentication.BeginStepUpWebAuthnAsync(http.CurrentUser().SessionId, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(ceremony, c => ApiResults.Ok(new WebAuthnOptionsDto(System.Text.Json.JsonDocument.Parse(c.OptionsJson).RootElement.Clone(), c.ExpiresAt)));
    }

    /// <summary>Longest revocation reason kept (it goes to the audit trail).</summary>
    internal const int MaxReasonLength = 500;

    private static async Task<IResult> ListSessionsAsync(Guid? user, bool? all, HttpContext http, [FromServices] ISessionManagement sessions)
    {
        if (all is true && user is not null)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/all", CommonErrorCodes.ValueNotAllowed)]));
        }

        // `all=true`: every user's sessions (admin.sessions.view, checked by the service); `user`: that user's; neither: the caller's.
        var current = http.CurrentUser();
        var forUser = all is true ? (UserId?)null : user is { } id ? UserId.From(id) : current.UserId;
        var list = await sessions.ListAsync(current.UserId, forUser, http.RequestAborted).ConfigureAwait(false);
        return list.TryGetValue(out var found, out var error)
            ? ApiResults.Page(await SessionDto.OfAsync([.. found], http).ConfigureAwait(false), null)
            : HttpResults.Problem(error);
    }

    private static async Task<IResult> RevokeSessionAsync(Guid id, string? reason, HttpContext http, [FromServices] ISessionManagement sessions)
    {
        if (reason is { Length: > MaxReasonLength })
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/reason", CommonErrorCodes.ValueTooLong, ("max", MaxReasonLength))]));
        }

        var why = string.IsNullOrWhiteSpace(reason) ? "api" : reason.Trim();
        return HttpResults.From(await sessions.RevokeAsync(http.CurrentUser().UserId, SessionId.From(id), why, http.RequestAborted).ConfigureAwait(false));
    }

    internal static IResult Outcome(SignInOutcome outcome, HttpContext http) => outcome switch
    {
        SignInOutcome.Signed signed => ApiResults.Ok<SignInAnswer>(TokensDto.Of(signed.Tokens, signed.User, http)),
        SignInOutcome.MfaRequired mfa => ApiResults.Ok<SignInAnswer>(new SecondFactorStepDto(mfa.MfaToken, mfa.Methods)),
        SignInOutcome.PasswordChangeRequired change => ApiResults.Ok<SignInAnswer>(new ChangePasswordStepDto(change.ChangeToken)),
        SignInOutcome.MfaEnrolmentRequired enrol => ApiResults.Ok<SignInAnswer>(new EnrolmentStepDto(enrol.EnrolmentToken)),
        _ => HttpResults.Problem(Error.Internal("unknown sign-in outcome")),
    };

    /// <summary>The tokens with the user they are for: a client that starts again knows only its refresh token.</summary>
    private static async Task<TokensDto> TokensAsync(TokenPair pair, HttpContext http)
    {
        var session = await http.RequestServices.GetRequiredService<ISessionRegistry>().GetAsync(pair.Session, http.RequestAborted).ConfigureAwait(false);
        var user = session.TryGetValue(out var current, out _) && http.RequestServices.GetRequiredService<IUserDirectory>().Get(current.UserId).TryGetValue(out var found, out _)
            ? found
            : null;
        return TokensDto.Of(pair, user, http);
    }

    private static void Required(string? value, string path, List<FieldError> fields)
    {
        if (string.IsNullOrEmpty(value))
        {
            fields.Add(FieldError.Create(path, CommonErrorCodes.ValueRequired));
        }
    }

    internal static ClientContext? Client(HttpContext http, string? kind, string? instanceId, string? workstationId, string? side, List<FieldError> fields,
        string? workstationName = null)
    {
        if (!Enum.TryParse<ClientKind>(kind, ignoreCase: true, out var clientKind) || !Enum.IsDefined(clientKind) || int.TryParse(kind, out _))
        {
            fields.Add(FieldError.Create("/clientKind", CommonErrorCodes.ValueNotAllowed));
            return null;
        }

        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.Length > 128)
        {
            fields.Add(FieldError.Create("/clientInstanceId", CommonErrorCodes.ValueRequired));
            return null;
        }

        var sessionSide = SessionSide.Operation;
        if (!string.IsNullOrEmpty(side) && (!Enum.TryParse(side, ignoreCase: true, out sessionSide) || !Enum.IsDefined(sessionSide) || int.TryParse(side, out _)))
        {
            fields.Add(FieldError.Create("/side", CommonErrorCodes.ValueNotAllowed));
            return null;
        }

        if (WorkstationNames.Check(workstationName, "/workstationName", out var name) is { } refused)
        {
            fields.Add(refused);
            return null;
        }

        return new ClientContext(clientKind, instanceId, workstationId, http.Connection.RemoteIpAddress,
            http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null, Side: sessionSide, WorkstationName: name);
    }

    /// <summary>
    /// A token pair, with the nodes the client reconnects to when its node is lost (CLU §10; empty on a single node). <paramref name="RefreshToken"/> is
    /// <see langword="null"/> for the web client, which gets it in a cookie (<see cref="WebSessionCookies"/>). <paramref name="IdleLock"/>: when
    /// the client locks its screen (spec UIO §4.2).
    /// </summary>
    internal sealed record TokensDto(string AccessToken, DateTimeOffset AccessExpiresAt, string? RefreshToken, DateTimeOffset RefreshExpiresAt, Guid SessionId, UserDto? User,
        IReadOnlyList<ClientNodeDto> Nodes, IdleLockDto? IdleLock) : SignInAnswer
    {
        /// <summary>The one place where tokens leave the service: every sign-in and every refresh ends here.</summary>
        public static TokensDto Of(TokenPair pair, User? user, HttpContext http)
        {
            var web = pair.ClientKind == ClientKind.Web;
            if (web)
            {
                WebSessionCookies.Set(http, pair.RefreshToken);
            }

            return new(pair.AccessToken, pair.AccessExpiresAt, web ? null : pair.RefreshToken, pair.RefreshExpiresAt, pair.Session.Value, user is null ? null : UserDto.Of(user), ClientNodeDto.All(http),
                user is null ? null : IdleLockDto.Of(user));
        }
    }

    /// <summary>A client locks its screen after <paramref name="Seconds"/> without input, never when it is <see langword="null"/>; without a <paramref name="Password"/> here the person can only sign out.</summary>
    internal sealed record IdleLockDto(int? Seconds, bool Password)
    {
        public static IdleLockDto Of(User user) => new(user.SessionPolicy.IdleLock == TimeSpan.Zero ? null : (int)user.SessionPolicy.IdleLock.TotalSeconds, user.AuthSource is AuthSource.Local or AuthSource.Directory);
    }

    /// <summary>A node clients can reconnect to.</summary>
    internal sealed record ClientNodeDto(string Url, IReadOnlyList<string> Roles)
    {
        public static IReadOnlyList<ClientNodeDto> All(HttpContext http) =>
            http.RequestServices.GetService<IClientNodeList>() is { } list ? [.. list.Nodes.Select(n => new ClientNodeDto(n.Url.ToString(), n.Roles))] : [];
    }

    /// <summary>User JSON (IDN §7.2): never password hashes, TOTP secrets or recovery codes.</summary>
    internal sealed record UserDto(Guid Id, string Login, string DisplayName, string? Email, string? Phone, string Language, string? TimeZone, string Kind,
        bool Enabled, bool Administrator, bool MustChangePassword, DateTimeOffset? LastSignInAt, long Version)
    {
        public static UserDto Of(User u) => new(u.Id.Value, u.Login, u.DisplayName, u.Email, u.Phone, u.Language, u.TimeZone,
            System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(u.Kind.ToString()), u.Enabled, u.Administrator, u.MustChangePassword, u.LastSignInAt, u.Version);
    }

    internal sealed record SessionDto(Guid Id, Guid UserId, string ClientKind, string ClientInstanceId, string? WorkstationId, string? RemoteIp,
        DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt, DateTimeOffset ExpiresAt, string Side, string? WorkstationName, bool WorkstationVerified)
    {
        /// <summary>The sessions, with the name of each workstation: the enrolled one of a verified workstation, else what the client called it.</summary>
        public static async Task<IReadOnlyList<SessionDto>> OfAsync(IReadOnlyCollection<Session> sessions, HttpContext http)
        {
            var enrolled = sessions.Select(EnrolledId).OfType<Guid>().Distinct().ToList();
            var names = enrolled.Count == 0 ? new Dictionary<Guid, string>()
                : await http.RequestServices.GetRequiredService<IWorkstationService>().NamesAsync(enrolled, http.RequestAborted).ConfigureAwait(false);
            return [.. sessions.Select(s => Of(s, EnrolledId(s) is { } id ? names.GetValueOrDefault(id) : s.WorkstationName))];
        }

        private static Guid? EnrolledId(Session s) => s.WorkstationVerified && Guid.TryParse(s.WorkstationId, out var id) ? id : null;

        private static SessionDto Of(Session s, string? workstationName) => new(s.Id.Value, s.UserId.Value, s.ClientKind.ToString().ToLowerInvariant(), s.ClientInstanceId,
            s.WorkstationId, s.RemoteIp, s.CreatedAt, s.LastActivityAt, s.ExpiresAt, s.Side.ToString().ToLowerInvariant(),
            workstationName, s.WorkstationVerified);
    }

    internal sealed record MfaDto(bool TotpEnrolled, int WebAuthnCredentials, int RecoveryCodesRemaining);

    internal sealed record MeDto(UserDto User, SessionDto Session, IReadOnlyList<string> Permissions, MfaDto Mfa, IdleLockDto IdleLock);
}
