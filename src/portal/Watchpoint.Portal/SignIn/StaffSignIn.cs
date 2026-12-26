using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.SignIn;

/// <summary>
/// Sign-in of the staff with the company's provider (spec LPT §4). The provider must say that it checked a second factor. Whoever
/// comes for the first time gets an account without a role, which opens nothing until a <c>staff.admin</c> gives one.
/// </summary>
internal sealed partial class StaffSignIn(
    PortalDbContext db, UserManager<PortalUser> users, SignInService signIn, IOptions<PortalOptions> options, TimeProvider time, ILogger<StaffSignIn> logger)
{
    public const string Name = "Staff";

    /// <summary>Where the browser goes when the sign-in was refused; the page tells the person to ask an administrator.</summary>
    public const string RefusedPage = Pages.Staff + "/sign-in?refused=1";

    public static void Configure(OpenIdConnectOptions options, StaffSignInOptions settings)
    {
        options.Authority = settings.Authority;
        options.ClientId = settings.ClientId;
        options.ClientSecret = settings.ClientSecret;
        options.CallbackPath = "/api/v1/session/staff/callback";
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.SignInScheme = SessionAuthentication.Name;
        options.NonceCookie.SameSite = options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.Events.OnTicketReceived = context => context.HttpContext.RequestServices.GetRequiredService<StaffSignIn>().ReceivedAsync(context);
        options.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect(RefusedPage);
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    // The provider's answer is checked completely by now: signature, issuer, audience, time, state and nonce.
    private async Task ReceivedAsync(TicketReceivedContext context)
    {
        var ct = context.HttpContext.RequestAborted;
        var claims = context.Principal!;
        var methods = options.Value.StaffSignIn.SecondFactorMethods is { Length: > 0 } configured ? configured : ["mfa"];
        var subject = claims.FindFirst("sub")?.Value;
        var target = RefusedPage;
        if (subject is null || !claims.FindAll("amr").Any(c => methods.Contains(c.Value, StringComparer.Ordinal)))
        {
            LogNoSecondFactor();
        }
        else
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // One at a time: two first visits must not make two accounts or two first administrators.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6041)", ct);
            var user = await users.FindByLoginAsync(Name, subject) ?? await CreateAsync(subject, claims.FindFirst("name")?.Value, claims.FindFirst("email")?.Value);
            if (user.DisabledAt is null)
            {
                await MakeFirstAdministratorAsync(user, subject, ct);
                await signIn.CompleteAsync(context.HttpContext, user, ct);
                target = Pages.Staff;
            }

            await transaction.CommitAsync(ct);
        }

        context.Response.Redirect(target);
        context.HandleResponse();
    }

    private async Task<PortalUser> CreateAsync(string subject, string? name, string? email)
    {
        var user = new PortalUser
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            UserName = $"staff:{subject}",
            Email = email,
            DisplayName = name is { Length: > 0 and <= 200 } ? name : "Staff",
            Language = "en",
            CreatedAt = time.GetUtcNow(),
        };
        db.Record(time.GetUtcNow(), user.Id, "account.created", user.Id);
        Require(await users.CreateAsync(user));
        Require(await users.AddLoginAsync(user, new UserLoginInfo(Name, subject, null)));
        return user;
    }

    private async Task MakeFirstAdministratorAsync(PortalUser user, string subject, CancellationToken ct)
    {
        if (subject == options.Value.StaffSignIn.FirstAdministrator
            && !await db.Users.AnyAsync(u => u.DisabledAt == null && u.Roles.Any(r => r.Role == Roles.StaffAdmin), ct))
        {
            db.UserRoles.Add(new UserRole { UserId = user.Id, Role = Roles.StaffAdmin });
            db.Record(time.GetUtcNow(), null, "account.firstAdministrator", user.Id);
        }
    }

    private static void Require(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"The staff account was not saved: {string.Join(", ", result.Errors.Select(e => e.Code))}.");
        }
    }

    [LoggerMessage(6043, LogLevel.Warning, "A staff sign-in was refused: the provider names no person or no second factor")]
    private partial void LogNoSecondFactor();
}
