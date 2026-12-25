using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.SignIn;

/// <summary>
/// Sign-in of customers and partners: password, then the second factor (spec LPT §4). Every refusal is the same answer, whether the
/// account exists, is disabled, is locked or belongs to the staff.
/// </summary>
internal sealed partial class SignInService(
    PortalDbContext db, UserManager<PortalUser> users, SessionStore sessions, IDataProtectionProvider protection, TimeProvider time, ILogger<SignInService> logger)
{
    private const int RecoveryCodeCount = 10;

    // A password hash of nobody: checking it takes as long as checking a real one.
    private static readonly string _nobody = new PasswordHasher<PortalUser>(Microsoft.Extensions.Options.Options.Create(PasswordHashing()))
        .HashPassword(null!, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));

    private readonly IDataProtector _secrets = protection.CreateProtector("Watchpoint.Portal.AuthenticatorSecret");

    public static PasswordHasherOptions PasswordHashing() => new() { IterationCount = 210_000 };

    /// <summary>Whether this person must have a second factor: partners always, customers when their organisation says so.</summary>
    public static bool NeedsSecondFactor(PortalUser user) => user.Organisation is not { Kind: OrganisationKind.Customer, RequireSecondFactor: false };

    public async Task<Outcome<SessionStage>> PasswordAsync(HttpContext context, string email, string password, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var name = users.NormalizeName(email);
        var user = await LockAsync(u => u.NormalizedUserName == name, ct);
        var usable = user is { PasswordHash: not null, OrganisationId: not null, DisabledAt: null, Organisation.DisabledAt: null } && !await users.IsLockedOutAsync(user);
        var correct = users.PasswordHasher.VerifyHashedPassword(user!, usable ? user!.PasswordHash! : _nobody, password) != PasswordVerificationResult.Failed;
        if (!usable || !correct)
        {
            if (usable)
            {
                await FailedAsync(user!, "password", ct);
            }

            LogRefused("password");
            await transaction.CommitAsync(ct);
            return Problems.SignInRefused;
        }

        var stage = user!.TwoFactorEnabled ? SessionStage.SecondFactor
            : NeedsSecondFactor(user) ? SessionStage.SecondFactorSetup
            : SessionStage.Complete;
        await (stage == SessionStage.Complete ? CompleteAsync(context, user, ct) : sessions.StartAsync(context, user.Id, stage, ct));
        await transaction.CommitAsync(ct);
        return stage;
    }

    /// <summary>The code of the app, or one of the recovery codes.</summary>
    public async Task<Outcome<SessionStage>> SecondFactorAsync(HttpContext context, string code, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await PendingAsync(context, SessionStage.SecondFactor, ct) is not { } user)
        {
            return Problems.SignInRefused;
        }

        if (await users.IsLockedOutAsync(user) || !(AcceptCode(user, code) || AcceptRecoveryCode(user, code)))
        {
            await FailedAsync(user, "secondFactor", ct);
            LogRefused("secondFactor");
            await transaction.CommitAsync(ct);
            return Problems.SignInRefused;
        }

        await CompleteAsync(context, user, ct);
        await transaction.CommitAsync(ct);
        return SessionStage.Complete;
    }

    /// <summary>Makes a new secret for the authenticator app; it counts when the first code of it was given.</summary>
    public async Task<Outcome<SecondFactorSetup>> StartSetupAsync(HttpContext context, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await SetupUserAsync(context, ct) is not { } user)
        {
            return Problems.SecondFactorNotOpen;
        }

        var secret = RandomNumberGenerator.GetBytes(Authenticator.SecretLength);
        user.AuthenticatorSecret = _secrets.Protect(secret);
        user.AuthenticatorStep = 0;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        var text = Authenticator.Text(secret);
        return new SecondFactorSetup(text, $"otpauth://totp/Watchpoint:{Uri.EscapeDataString(user.Email!)}?secret={text}&issuer=Watchpoint");
    }

    /// <summary>Turns the second factor on, completes the sign-in and hands out the recovery codes, this one time.</summary>
    public async Task<Outcome<RecoveryCodes>> ConfirmSetupAsync(HttpContext context, string code, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await SetupUserAsync(context, ct) is not { } user)
        {
            return Problems.SecondFactorNotOpen;
        }

        if (!AcceptCode(user, code))
        {
            return Problems.CodeWrong;
        }

        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => Authenticator.Text(RandomNumberGenerator.GetBytes(10))).ToArray();
        user.TwoFactorEnabled = true;
        user.RecoveryCodes = [.. codes.Select(HashOf)];
        db.Record(time.GetUtcNow(), user.Id, "account.secondFactorOn", user.Id, user.OrganisationId);
        await CompleteAsync(context, user, ct);
        await transaction.CommitAsync(ct);
        return new RecoveryCodes(codes);
    }

    /// <summary>Sets a password with the link of an invitation or of "forgot password". The link is good for one use, 24 hours.</summary>
    public async Task<Outcome<None>> SetPasswordAsync(Guid userId, string token, string password, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await LockAsync(u => u.Id == userId, ct);
        if (user is not { OrganisationId: not null, DisabledAt: null, Organisation.DisabledAt: null })
        {
            return Problems.LinkInvalid;
        }

        var result = await users.ResetPasswordAsync(user, token, password);
        if (!result.Succeeded)
        {
            return result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken)) ? Problems.LinkInvalid : Problems.PasswordWeak;
        }

        user.EmailConfirmed = true;
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        db.Record(time.GetUtcNow(), user.Id, "account.passwordSet", user.Id, user.OrganisationId);
        await db.SaveChangesAsync(ct);
        await sessions.EndAllAsync(user.Id, ct);
        await transaction.CommitAsync(ct);
        return default(None);
    }

    /// <summary>Records a complete sign-in and starts the session.</summary>
    public async Task CompleteAsync(HttpContext context, PortalUser user, CancellationToken ct)
    {
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        db.Record(time.GetUtcNow(), user.Id, "account.signedIn", user.Id, user.OrganisationId);
        await sessions.StartAsync(context, user.Id, SessionStage.Complete, ct);
        LogSignedIn(user.Id);
    }

    // The row stays locked until the transaction ends: many attempts at the same moment count one after the other.
    private async Task<PortalUser?> LockAsync(System.Linq.Expressions.Expression<Func<PortalUser, bool>> which, CancellationToken ct)
    {
        var id = await db.Users.Where(which).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct);
        return id is null ? null : await db.Users.FromSql($"SELECT * FROM portal.users WHERE id = {id} FOR UPDATE").Include(u => u.Organisation).SingleAsync(ct);
    }

    private async Task<PortalUser?> PendingAsync(HttpContext context, SessionStage stage, CancellationToken ct) =>
        context.Features.Get<CurrentSession>() is { } session && session.Stage == stage ? await LockAsync(u => u.Id == session.UserId, ct) : null;

    // During a sign-in that needs it, or by choice of somebody who is signed in and has none. An existing one is only reset by an administrator.
    private async Task<PortalUser?> SetupUserAsync(HttpContext context, CancellationToken ct)
    {
        var user = await PendingAsync(context, SessionStage.SecondFactorSetup, ct) ?? await PendingAsync(context, SessionStage.Complete, ct);
        return user is { TwoFactorEnabled: false, OrganisationId: not null } ? user : null;
    }

    private bool AcceptCode(PortalUser user, string code)
    {
        if (user.AuthenticatorSecret is null || Authenticator.Match(_secrets.Unprotect(user.AuthenticatorSecret), code, time.GetUtcNow(), user.AuthenticatorStep) is not { } step)
        {
            return false;
        }

        user.AuthenticatorStep = step;
        return true;
    }

    private static bool AcceptRecoveryCode(PortalUser user, string code)
    {
        var hash = HashOf(code.Trim().ToUpperInvariant());
        var left = user.RecoveryCodes.Where(c => !c.AsSpan().SequenceEqual(hash)).ToList();
        var accepted = left.Count < user.RecoveryCodes.Count;
        user.RecoveryCodes = left;
        return accepted;
    }

    private async Task FailedAsync(PortalUser user, string step, CancellationToken ct)
    {
        await users.AccessFailedAsync(user);
        db.Record(time.GetUtcNow(), null, "account.signInFailed", user.Id, user.OrganisationId, new { step, locked = await users.IsLockedOutAsync(user) });
        await db.SaveChangesAsync(ct);
    }

    private static byte[] HashOf(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    [LoggerMessage(6041, LogLevel.Information, "User {UserId} signed in")]
    private partial void LogSignedIn(Guid userId);

    [LoggerMessage(6042, LogLevel.Warning, "A sign-in was refused at the step {Step}")]
    private partial void LogRefused(string step);
}

internal sealed record SecondFactorSetup(string Secret, string Uri);

internal sealed record RecoveryCodes(IReadOnlyList<string> Codes);
