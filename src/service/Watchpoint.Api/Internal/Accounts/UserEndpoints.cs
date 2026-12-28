using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Accounts;

/// <summary>
/// User administration endpoints (spec IDN §7.2): reads with the full user JSON, create, change (<c>If-Match</c>, a JSON
/// <c>null</c> clears an optional field), delete, password reset, unlock, MFA reset and lockout state.
/// </summary>
internal static class UserEndpoints
{
    public const string UsersEdit = "config.users.edit";

    private static readonly PermissionCode _rightsEdit = PermissionCode.FromTrusted("config.rights.edit");

    private const string Origin = "api";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var read = endpoints.MapGroup("/api/v1/users").WithTags("Users").RequirePermission(AuthEndpoints.UsersView);
        read.MapGet("/", ListUsers).WithPaging().Produces<PageDto<UserDetailDto>>().WithName("Users_ListUsers").WithSummary("Users");
        read.MapGet("/{id:guid}", GetUserAsync).Produces<UserDetailDto>().WithName("Users_GetUser").WithSummary("One user");
        read.MapGet("/{id:guid}/lockout", LockoutAsync).Produces<LockoutDto>().WithName("Users_GetLockout").WithSummary("Lockout state of a user");

        var write = endpoints.MapGroup("/api/v1/users").WithTags("Users").RequirePermission(UsersEdit).ConfigurationEndpoint();
        write.MapPost("/", CreateAsync).Produces<UserDetailDto>(StatusCodes.Status201Created).WithName("Users_CreateUser").WithSummary("Create a user");
        write.MapPatch("/{id:guid}", UpdateAsync).Versioned().Produces<UserDetailDto>().WithName("Users_UpdateUser").WithSummary("Change a user (null clears an optional field)");
        write.MapDelete("/{id:guid}", DeleteAsync).Produces(StatusCodes.Status204NoContent).WithName("Users_DeleteUser").WithSummary("Delete a user");
        write.MapPost("/{id:guid}/password", ResetPasswordAsync).Produces(StatusCodes.Status204NoContent).WithName("Users_ResetPassword").WithSummary("Administrator password reset");
        write.MapPost("/{id:guid}/unlock", UnlockAsync).Produces(StatusCodes.Status204NoContent).WithName("Users_Unlock").WithSummary("Lift a lockout");
        write.MapPost("/{id:guid}/mfa/reset", ResetMfaAsync).Produces(StatusCodes.Status204NoContent).WithName("Users_ResetMfa").WithSummary("Administrator MFA reset (audited)");
    }

    internal sealed record PasswordBody(string? Password, bool MustChange = true);

    internal sealed record SessionPolicyDto(int MaxConcurrentSessions, int IdleLockMinutes, int MaxSessionLengthMinutes)
    {
        public static SessionPolicyDto Of(SessionPolicy p) =>
            new(p.MaxConcurrentSessions, (int)p.IdleLock.TotalMinutes, (int)p.MaxSessionLength.TotalMinutes);
    }

    /// <summary>The user JSON of the administration endpoints (IDN §7.2): never a password hash, TOTP secret or recovery code.</summary>
    internal sealed record UserDetailDto(
        Guid Id,
        string Login,
        string DisplayName,
        string? Email,
        string? Phone,
        string Language,
        string? TimeZone,
        string Kind,
        bool Enabled,
        bool Administrator,
        string AuthSource,
        string? ExternalProvider,
        DateTimeOffset? ValidFrom,
        DateTimeOffset? ValidUntil,
        IReadOnlyList<string> AllowedClients,
        IReadOnlyList<string> AllowedWorkstations,
        SessionPolicyDto SessionPolicy,
        string Mfa,
        bool? MfaEnrolled,
        bool MustChangePassword,
        DateTimeOffset? PasswordChangedAt,
        DateTimeOffset? LastSignInAt,
        string? Notes,
        long Version)
    {
        public static UserDetailDto Of(User u, bool? mfaEnrolled = null) => new(
            u.Id.Value, u.Login, u.DisplayName, u.Email, u.Phone, u.Language, u.TimeZone, Camel(u.Kind), u.Enabled, u.Administrator,
            Camel(u.AuthSource), u.ExternalProvider, u.ValidFrom, u.ValidUntil,
            [.. u.AllowedClients.Select(Camel).Order(StringComparer.Ordinal)], u.AllowedWorkstations, SessionPolicyDto.Of(u.SessionPolicy), Camel(u.Mfa),
            mfaEnrolled, u.MustChangePassword, u.PasswordChangedAt, u.LastSignInAt, u.Notes, u.Version);
    }

    internal sealed record LockoutDto(DateTimeOffset? LockedUntil, int RecentFailures, int LockCount24h);

    private static string Camel<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static IResult ListUsers(HttpContext http, string? text, [FromServices] IUserDirectory users) =>
        HttpResults.From(http.Paging(), p =>
        {
            var page = users.Query(new UserQuery(Text: text), p.Page);
            return ApiResults.Page(page.Items.Select(u => UserDetailDto.Of(u)).ToList(), page.NextCursor);
        });

    private static async Task<IResult> GetUserAsync(Guid id, HttpContext http, [FromServices] IUserDirectory users, [FromServices] IMfaService mfa)
    {
        if (!users.Get(UserId.From(id)).TryGetValue(out var user, out var error))
        {
            return HttpResults.Problem(error);
        }

        var status = await mfa.GetStatusAsync(user.Id, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.Versioned(UserDetailDto.Of(user, status.HasMethod), user.Version);
    }

    private static async Task<IResult> LockoutAsync(Guid id, HttpContext http, [FromServices] IUserDirectory users, [FromServices] ILockoutManager lockout)
    {
        if (!users.Get(UserId.From(id)).TryGetValue(out _, out var error))
        {
            return HttpResults.Problem(error);
        }

        var status = await lockout.GetStatusAsync(UserId.From(id), http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Ok(status is null ? new LockoutDto(null, 0, 0) : new LockoutDto(status.LockedUntil, status.RecentFailures, status.LockCount24h));
    }

    private static async Task<IResult> CreateAsync(JsonElement body, HttpContext http, [FromServices] IUserDirectory users)
    {
        var fields = new List<FieldError>();
        var reader = new UserJson(body, fields);
        var login = reader.RequiredString("login");
        var displayName = reader.RequiredString("displayName");
        var update = reader.Read(creating: true);
        var password = reader.OptionalString("password");
        var mustChange = reader.Bool("mustChangePassword") ?? false;
        reader.RejectUnknown();
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        // A script user is there to hold rights: making one takes both. It never signs in, so there is nothing to sign in with (U2).
        if (update.Kind == UserKind.Script)
        {
            if (!await http.CurrentUser().HasPermissionAsync(_rightsEdit, http.RequestAborted).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(_rightsEdit));
            }

            if (password is not null)
            {
                fields.Add(FieldError.Create("/password", CommonErrorCodes.ValueNotAllowed));
            }

            if (update.AuthSource is not (null or AuthSource.None))
            {
                fields.Add(FieldError.Create("/authSource", CommonErrorCodes.ValueNotAllowed));
            }

            if (fields.Count > 0)
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
            }
        }

        var created = new NewUser(login!, displayName!, update.Email, update.Phone, update.Language ?? "en", update.TimeZone, update.Kind ?? UserKind.Person,
            update.Enabled ?? true, update.Administrator ?? false, update.AuthSource ?? AuthSource.Local, update.ExternalId, update.ExternalProvider,
            update.ValidFrom, update.ValidUntil, update.AllowedClients, update.AllowedWorkstations, update.SessionPolicy, update.Mfa ?? MfaPolicy.Inherit,
            mustChange, update.Notes);
        var result = await users.CreateAsync(created, password, new ChangeContext(http.CurrentUser().UserId, Origin), http.RequestAborted).ConfigureAwait(false);
        if (!result.TryGetValue(out var newId, out var error))
        {
            return HttpResults.Problem(error);
        }

        return HttpResults.From(users.Get(newId), u => HttpResults.CreatedVersioned("/api/v1/users/" + u.Id.Value, UserDetailDto.Of(u), u.Version));
    }

    private static async Task<IResult> UpdateAsync(Guid id, JsonElement body, HttpContext http, [FromServices] IUserDirectory users)
    {
        var fields = new List<FieldError>();
        var reader = new UserJson(body, fields);
        var update = reader.Read(creating: false);
        reader.RejectUnknown();
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var userId = UserId.From(id);
        var result = await users.UpdateAsync(userId, update, http.ExpectedVersion() ?? -1, new ChangeContext(http.CurrentUser().UserId, Origin), http.RequestAborted)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return HttpResults.Problem(result.Error);
        }

        return HttpResults.From(users.Get(userId), u => HttpResults.Versioned(UserDetailDto.Of(u), u.Version));
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext http, [FromServices] IUserDirectory users) =>
        HttpResults.From(await users.DeleteAsync(UserId.From(id), new ChangeContext(http.CurrentUser().UserId, Origin), http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ResetPasswordAsync(Guid id, PasswordBody body, HttpContext http, [FromServices] IUserDirectory users)
    {
        if (string.IsNullOrEmpty(body.Password))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/password", CommonErrorCodes.ValueRequired)]));
        }

        return HttpResults.From(await users.SetPasswordAsync(UserId.From(id), body.Password, body.MustChange, new ChangeContext(http.CurrentUser().UserId, Origin),
            http.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> UnlockAsync(Guid id, HttpContext http, [FromServices] IUserDirectory users, [FromServices] ILockoutManager lockout)
    {
        if (!users.Get(UserId.From(id)).TryGetValue(out _, out var error))
        {
            return HttpResults.Problem(error);
        }

        return HttpResults.From(await lockout.UnlockAsync(UserId.From(id), new ChangeContext(http.CurrentUser().UserId, Origin), http.RequestAborted)
            .ConfigureAwait(false));
    }

    private static async Task<IResult> ResetMfaAsync(Guid id, HttpContext http, [FromServices] IUserDirectory users, [FromServices] IMfaService mfa)
    {
        if (!users.Get(UserId.From(id)).TryGetValue(out _, out var error))
        {
            return HttpResults.Problem(error);
        }

        return HttpResults.From(await mfa.ResetAsync(UserId.From(id), new ChangeContext(http.CurrentUser().UserId, Origin), http.RequestAborted).ConfigureAwait(false));
    }

    /// <summary>
    /// Reads the user JSON of a create or change: each known property once, with its JSON pointer on errors; an absent
    /// property keeps the value, <c>null</c> clears an optional one (e-mail, phone, time zone, validity).
    /// </summary>
    private sealed class UserJson(JsonElement body, List<FieldError> fields)
    {
        private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
        {
            "login", "password", "mustChangePassword", "displayName", "email", "phone", "language", "timeZone", "kind", "enabled", "administrator",
            "authSource", "externalId", "externalProvider", "validFrom", "validUntil", "allowedClients", "allowedWorkstations", "sessionPolicy", "mfa", "notes",
        };

        private readonly HashSet<string> _read = new(StringComparer.Ordinal);

        public UserUpdate Read(bool creating)
        {
            if (body.ValueKind != JsonValueKind.Object)
            {
                fields.Add(FieldError.Create("/", CommonErrorCodes.ValueInvalidFormat));
                return new UserUpdate();
            }

            var clear = UserClearFields.None;
            var displayName = creating ? null : NonEmptyString("displayName");
            var email = Clearable("email", UserClearFields.Email, ref clear);
            var phone = Clearable("phone", UserClearFields.Phone, ref clear);
            var language = NonEmptyString("language");
            var timeZone = Clearable("timeZone", UserClearFields.TimeZone, ref clear);
            if (timeZone is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
            {
                fields.Add(FieldError.Create("/timeZone", CommonErrorCodes.ValueNotAllowed));
            }

            var kind = Enum<UserKind>("kind", creating ? [UserKind.Person, UserKind.Template, UserKind.Script] : [UserKind.Person, UserKind.Template]);
            var enabled = Bool("enabled");
            var administrator = Bool("administrator");
            var authSource = Enum<AuthSource>("authSource", AuthSource.Local, AuthSource.Directory, AuthSource.Oidc, AuthSource.None);
            var externalId = NonEmptyString("externalId");
            var externalProvider = NonEmptyString("externalProvider");
            var validFrom = Instant("validFrom", UserClearFields.ValidFrom, ref clear);
            var validUntil = Instant("validUntil", UserClearFields.ValidUntil, ref clear);
            if (validFrom is { } from && validUntil is { } until && until <= from)
            {
                fields.Add(FieldError.Create("/validUntil", CommonErrorCodes.ValueOutOfRange));
            }

            var clients = Clients();
            var workstations = Strings("allowedWorkstations");
            var policy = Policy();
            var mfa = Enum<MfaPolicy>("mfa", MfaPolicy.Inherit, MfaPolicy.Required, MfaPolicy.NotRequired);
            var notes = Take("notes") is { } n ? n.ValueKind == JsonValueKind.String ? n.GetString() : Invalid<string>("/notes") : null;
            return new UserUpdate(displayName, email, phone, language, timeZone, kind, enabled, administrator, authSource, externalId, externalProvider,
                validFrom, validUntil, clients, workstations, policy, mfa, notes, clear);
        }

        public string? RequiredString(string name)
        {
            var value = Take(name);
            if (value is not { ValueKind: JsonValueKind.String } || string.IsNullOrWhiteSpace(value.Value.GetString()))
            {
                fields.Add(FieldError.Create("/" + name, CommonErrorCodes.ValueRequired));
                return null;
            }

            return value.Value.GetString()!.Trim();
        }

        public string? OptionalString(string name) =>
            Take(name) is not { } value || value.ValueKind == JsonValueKind.Null ? null
            : value.ValueKind == JsonValueKind.String ? value.GetString() : Invalid<string>("/" + name);

        public bool? Bool(string name) =>
            Take(name) is not { } value ? null
            : value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : Invalid<bool?>("/" + name);

        public void RejectUnknown()
        {
            if (body.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in body.EnumerateObject())
            {
                if (!Known.Contains(property.Name) || !_read.Contains(property.Name))
                {
                    fields.Add(FieldError.Create("/" + property.Name, CommonErrorCodes.ValueNotAllowed));
                }
            }
        }

        private JsonElement? Take(string name)
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value))
            {
                _read.Add(name);
                return value;
            }

            return null;
        }

        private T? Invalid<T>(string path)
        {
            fields.Add(FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat));
            return default;
        }

        private string? NonEmptyString(string name)
        {
            if (Take(name) is not { } value)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            {
                fields.Add(FieldError.Create("/" + name, CommonErrorCodes.ValueRequired));
                return null;
            }

            return value.GetString()!.Trim();
        }

        private string? Clearable(string name, UserClearFields flag, ref UserClearFields clear)
        {
            if (Take(name) is not { } value)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))
            {
                clear |= flag;
                return null;
            }

            return value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : Invalid<string>("/" + name);
        }

        private DateTimeOffset? Instant(string name, UserClearFields flag, ref UserClearFields clear)
        {
            if (Take(name) is not { } value)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Null)
            {
                clear |= flag;
                return null;
            }

            return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var instant) ? instant : Invalid<DateTimeOffset?>("/" + name);
        }

        private TEnum? Enum<TEnum>(string name, params TEnum[] allowed)
            where TEnum : struct, Enum
        {
            if (Take(name) is not { } value)
            {
                return null;
            }

            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            foreach (var candidate in allowed)
            {
                if (string.Equals(candidate.ToString(), text, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            fields.Add(FieldError.Create("/" + name, CommonErrorCodes.ValueNotAllowed));
            return null;
        }

        private IReadOnlyList<string>? Strings(string name)
        {
            if (Take(name) is not { } value)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            {
                return Invalid<IReadOnlyList<string>>("/" + name);
            }

            return [.. value.EnumerateArray().Select(item => item.GetString()!.Trim()).Where(item => item.Length > 0).Distinct(StringComparer.Ordinal)];
        }

        private HashSet<ClientKind>? Clients()
        {
            var names = Strings("allowedClients");
            if (names is null)
            {
                return null;
            }

            var kinds = new HashSet<ClientKind>();
            for (var i = 0; i < names.Count; i++)
            {
                if (System.Enum.TryParse<ClientKind>(names[i], ignoreCase: true, out var kind) && System.Enum.IsDefined(kind) && !int.TryParse(names[i], out _))
                {
                    kinds.Add(kind);
                }
                else
                {
                    fields.Add(FieldError.Create($"/allowedClients/{i}", CommonErrorCodes.ValueNotAllowed));
                }
            }

            return kinds;
        }

        private SessionPolicy? Policy()
        {
            if (Take("sessionPolicy") is not { } value)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                return Invalid<SessionPolicy>("/sessionPolicy");
            }

            int Number(string name, int min)
            {
                var path = "/sessionPolicy/" + name;
                if (!value.TryGetProperty(name, out var item))
                {
                    fields.Add(FieldError.Create(path, CommonErrorCodes.ValueRequired));
                    return min;
                }

                // TryGetInt32 throws on anything but a JSON number: a string, a boolean or null is a format error, not a 500.
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var number))
                {
                    fields.Add(FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat));
                    return min;
                }

                if (number < min)
                {
                    fields.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", min)));
                    return min;
                }

                return number;
            }

            return new SessionPolicy(Number("maxConcurrentSessions", 0), TimeSpan.FromMinutes(Number("idleLockMinutes", 0)),
                TimeSpan.FromMinutes(Number("maxSessionLengthMinutes", 1)));
        }
    }
}
