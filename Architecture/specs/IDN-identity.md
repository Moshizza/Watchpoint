# IDN — Identity (Users, Sign-In, Tokens, Sessions, MFA, Directories)

| | |
|---|---|
| Spec id | IDN |
| Projects | `src/service/Watchpoint.Identity` |
| Milestone | M1 (part 1: §4–§7), M3 (part 2: §8–§12) |
| Tasks | T1.18 (§4–§7), T1.18r (security review of §4–§7), T1.18s (settings binding, per-site issuer), T3.07 (§8–§9), T3.08 (§10–§12) |
| Design docs | [Users and rights §1, §4, §5](../../docs/modules/users-and-rights.md) |

## 1. Purpose and scope

User **accounts** and **authentication**: local passwords, directory (LDAP/AD) and OpenID
Connect sign-in, MFA (TOTP, WebAuthn), lockout, **tokens** and **sessions**, client kind binding,
break-glass access.

Not in scope: rights, user groups, templates and the rights-copy tool (RGT — IDN asks it for the
effective permissions summary through `IPermissionSummaryProvider`); audit storage (AUD — IDN emits
audit records through `IIdentityAuditSink`, which `Watchpoint.Audit` implements over `IAuditSink` in
T3.06; until then a logging sink writes them as events 2790–2792); system events (EVT implements
`ISystemEventSink`); maintenance mode policy (MNT implements `ISessionAdmission`).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, STO, SEC (signing keys, TOTP secrets, LDAP/OIDC client secrets), PIP (`WP_SYS` session records), Konscious.Security.Cryptography.Argon2 (MIT), System.IdentityModel.Tokens.Jwt / Microsoft.IdentityModel.* (MIT; also OIDC ID token validation), System.Formats.Asn1 (BCL; the LDAPv3 client is managed code, see §8 — not System.DirectoryServices.Protocols, whose Linux build wraps libldap and cannot enforce a custom CA or pin), Fido2NetLib (MIT; TOTP is forty lines of RFC 6238 in `Internal/Mfa/Totp.cs`, verified against the RFC vectors, no package) | API (authentication middleware), RGT, AUD, MNT, all clients |

## 3. Project layout

```
Watchpoint.Identity/
├── Contracts/
│   ├── User.cs, UserKind.cs, UserStatus.cs, ClientKind.cs, AuthSource.cs
│   ├── IUserDirectory.cs              (CRUD of accounts)
│   ├── IIdentityConfiguration.cs      (accounts and providers as published configuration, §4.1)
│   ├── IAuthenticationService.cs      (sign-in flows)
│   ├── ITokenService.cs, TokenPair.cs, AccessTokenClaims.cs
│   ├── ISessionRegistry.cs, Session.cs
│   ├── ISessionAdmission.cs           (hook: MNT, LIC seats)
│   ├── IPasswordPolicy.cs
│   ├── IMfaService.cs, ISessionManagement.cs, ILockoutManager.cs, ICurrentUserService.cs   (part 2)
│   ├── IIdentityAuditSink.cs, ISystemEventSink.cs, IPermissionSummaryProvider.cs           (hooks: AUD, EVT, RGT)
│   ├── IdentitySettings.cs            (§7.1 binding and validation)
│   ├── IdentityProvider.cs            (part 2: providers, settings, IIdentityProviderStore, IDirectoryMappingTarget hook: RGT)
│   ├── IOidcSignIn.cs                 (part 2: OIDC start / callback / exchange)
│   └── IdentityErrors.cs
├── Internal/
│   ├── Passwords/Argon2PasswordHasher.cs, PasswordPolicy.cs, BreachedPasswords.cs (embedded list)
│   ├── Tokens/JwtTokenService.cs, SigningKeyRing.cs, RefreshTokenStore.cs
│   ├── Sessions/SessionRegistry.cs
│   ├── Lockout/LockoutService.cs, SignInRateLimiter.cs
│   ├── Directory/LdapConnection.cs (managed LDAPv3 client), LdapFilter.cs, LdapEscaping.cs,
│   │             LdapAuthenticator.cs, DirectorySignIn.cs             (part 2)
│   ├── UserDirectory.cs, UserCache.cs, PrivilegeRules.cs, AdministratorRule.cs   (U4, U5, U8, U9 and U3: one place each)
│   ├── Configuration/IdentityConfiguration.cs, IdentityRules.cs, UserDocumentVersion.cs, UserWriteGate.cs   (§4.1)
│   ├── Providers/IdentityProviderStore.cs, ExternalAccountProvisioner.cs   (part 2)
│   ├── Oidc/OidcSignInService.cs, OidcStateStore.cs                 (part 2)
│   ├── Mfa/MfaService.cs, Totp.cs, RecoveryCodeGenerator.cs, WebAuthnService.cs   (part 2)
│   ├── PendingTokenStore.cs           (change, MFA, enrolment tokens and step-up proofs)
│   ├── Audit/LoggingIdentityAuditSink.cs, IdentityAuditor.cs
│   ├── Sessions/SessionManagement.cs, CurrentUserService.cs          (part 2; break-glass rules live in UserDirectory and AuthenticationService)
│   └── Storage/IdentityDbContext.cs (+ Postgres subclass, migrations)
├── IdentityModule.cs
└── IdentityLog.cs                     event ids 2700–2799
```

## 4. Users (part 1)

```csharp
public enum UserKind { Person, Template, Script, Federation, BreakGlass }
public enum UserStatus { Active, Disabled, Locked, Expired }      // Locked/Expired are computed views, see below
public enum AuthSource { Local, Directory, Oidc, None }           // None: templates and script identities
public enum ClientKind { Desktop, Web, Mobile, Api }
public enum SessionSide { Operation, Configuration }   // which UI a session is for (MNT §5.1, §5.2); Desktop only, else always Operation

public sealed record User(UserId Id, string Login, string DisplayName, string? Email, string? Phone,
    string Language /* SupportedCultures */, string? TimeZone, UserKind Kind, bool Enabled, bool Administrator,
    AuthSource AuthSource, string? ExternalId /* directory DN or OIDC subject */, string? ExternalProvider,
    DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil,
    IReadOnlySet<ClientKind> AllowedClients, IReadOnlyList<string> AllowedWorkstations /* workstation ids, empty = any */,
    SessionPolicy SessionPolicy, MfaPolicy Mfa, DateTimeOffset? PasswordChangedAt, bool MustChangePassword,
    DateTimeOffset? LastSignInAt, string? Notes, long Version);

public sealed record SessionPolicy(int MaxConcurrentSessions /* 0 = unlimited */, TimeSpan IdleLock /* client-side lock; zero = never */,
    TimeSpan MaxSessionLength);
public enum MfaPolicy { Inherit, Required, NotRequired }
```

Rules:

| # | Rule |
|---|---|
| U1 | `Login`: 2–64 chars, `^[A-Za-z0-9._@-]+$`, unique **case-insensitively** |
| U2 | `Template`, `Script` and `Federation` users cannot sign in (sign-in → `identity.signin.invalid_credentials`, no hint) and have `AuthSource.None` |
| U3 | At least one **active administrator** of kind Person must always exist, and one who **can sign in** when there is one now: enabled, valid today, with a local password or an enabled provider (deleting, disabling, demoting, expiring the last one, moving it to a source it cannot sign in with, or disabling or deleting its provider → `identity.user.last_administrator`). One rule, `AdministratorRule`, for direct changes of users and providers and for a publish (§4.1) |
| U4 | A user cannot change their own `Administrator`, `Enabled`, `Kind` |
| U5 | Only administrators can create administrators **or promote a user to administrator** (the acting user must be an enabled administrator; a change without acting user is the system: bootstrap, seed) |
| U6 | Effective status: `Disabled` if !Enabled; `Expired` if now ∉ [ValidFrom, ValidUntil]; `Locked` if a lockout is active; else `Active` |
| U7 | Deleting a user revokes all sessions; deletion is a soft delete (`deleted_at`) so history references stay resolvable; logins of deleted users can be reused after 30 days |
| U8 | Changing, deleting or setting the password of an **administrator** or a **break-glass** account needs an enabled administrator as acting user (else `identity.user.admin_required`, audited `Denied`); a change without acting user is the system. In `UserDirectory`, so every caller (API, CFG, rights copy, group bulk actions) is held to it; the rights copy of a non-administrator always leaves administrators out (RGT §8) |
| U9 | Setting **another** user's password, and changing another user's `AuthSource`, `ExternalId` or `ExternalProvider`, needs an enabled administrator too (same error and audit): these take over an account and its rights. Creating a user with a password stays `config.users.edit`; one's own password (`auth/change-password`, change token) is unaffected; giving the same values again is no change |
| U10 | **Restoring** a deleted account (the same id, by a published configuration, §4.1) needs an enabled administrator, whoever it was: the rights stored for its id come back with it |
| U11 | A `Script` or `Federation` user (the identity of a federation link, FED §7) is never an administrator (`identity.user.script_administrator` at `/administrator`), whoever asks and by whichever way: it acts with nobody signing in, so with the rights it was given and no more |

```csharp
public interface IUserDirectory
{
    Result<User> Get(UserId id);
    Result<User> FindByLogin(string login);                     // case-insensitive
    Page<User> Query(UserQuery query, PageRequest page);        // text, kind, enabled, authSource, admin
    Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct);
    Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct);
    Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct);
    Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct); // admin reset
    Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string @new, SessionId? currentSession, CancellationToken ct);
    event EventHandler<UserChangedEventArgs>? Changed;
}
```

`IUserNames.NameOf(id)` (T2.16c) gives other modules the display name for an answer that carries a record with a user in it (an alarm, a
command). It only reads the cache: `null` for an unknown or deleted user, no database access and no request for a refresh, so a list full of
deleted users costs nothing. It is no API: no endpoint takes ids from a client to look names up.

The synchronous reads (`Get`, `FindByLogin`, `Query`) are served from an in-memory **user cache**
and never open a database connection: Watchpoint's data sources open connections asynchronously
only (STO), so a synchronous query fails whenever the pool has no idle connection (#272). The
cache is loaded by the start-up task `Identity: load users and sessions` (phase `Configuration`,
order -20, with the sessions of §6.3, #369) or by the background refresh when that comes first (retried every second
until it succeeds, log 2750). Before the first load a read of users or sessions throws, and the node answers 503 (HST §6.1):
no token is accepted while the revocations are unknown. The cache is refreshed every 30 s and
about a second after a read missed; in a cluster also within about 2 s after another node wrote a user (STO §7.4, T9.02m), so
that an account disabled there counts here. Each change a
refresh finds (created, updated — `Version` differs —, deleted) raises `Changed`, which the
rights evaluator follows. The node's own writes (including `LastSignInAt`) update the cache at
once and raise `Changed` once, from the write. Writes can reach the cache in another order than they were saved (an
administrator disables a user while they sign in): the higher row version wins, in a write as in a refresh, and a
deleted user does not come back, unless a published configuration restores the account (§4.1): its row version is then higher than that of the
deletion.

`ChangeOwnPasswordAsync` revokes every session of the user except `currentSession` (all of them
when it is null) and treats a wrong `current` like a failed sign-in: it counts for the lockout
(§6.4) and is refused with `identity.signin.locked` while a lockout is active — otherwise a
stolen access token would allow unlimited guesses of the password.

### 4.1 Accounts and providers as published configuration (T3.02e)

`IIdentityConfiguration` is what CFG uses for `identity.user` and `identity.provider` (CFG §4): `CheckAsync` for drafts and `PrepareAsync` in the publish
transaction run the same `IdentityRules`, on the state **after all the changes** and for the acting user (an unknown one has no rights):

- **U1, U2** and the values, as field errors; the login never changes on an update; a directory or OIDC account needs an existing provider of that kind.
- **U3 on the whole:** at least one active administrator of kind Person stays, and at least one who **can sign in** when there is one now: valid today, with a
  local password or an enabled provider. Two changes that each remove one of the last two are refused together, and so is disabling the provider
  the last administrator signs in through.
- **U4, U5, U8, U9, U10** for the acting user, from the same `PrivilegeRules` as `UserDirectory`.
  Providers need an administrator (§8). A refusal in the publish transaction is audited `Denied`.
- The break-glass account is never published (`identity.breakglass.invalid`, which CFG answers as `config.publish.not_supported`).

A created or restored local account has no password, and one moved to another source loses its own. `VersionOf` is a hash of the configured fields: the row version
also grows with each sign-in. From `PrepareAsync` to `CompleteAsync` or `AbortAsync`, `UserDirectory` writes of this node wait (`UserWriteGate`) and those of
other nodes on the table lock. After the commit the user cache is current, the sessions of disabled, demoted, deleted and no longer signing-in accounts end,
`Changed` is raised, and `identity.userCreated` / `userUpdated` / `userDeleted` (Sensitive for administrators and a changed source) and `identity.providerChanged` are audited
without the fields. A new provider secret is a new vault secret, the old one is deleted after the commit, the new one after a rollback.

## 5. Passwords

- Hash: **Argon2id**, memory 64 MiB, iterations 3, parallelism 2, salt 16 bytes, output 32 bytes,
  encoded as PHC string `$argon2id$v=19$m=65536,t=3,p=2$<salt>$<hash>`. Parameters stored in the
  hash so they can be raised later; on successful sign-in with old parameters → rehash.
- The salt comes from the system CSPRNG, one per hash; hashes are compared in constant time.
- **Normalisation**: a password is normalised to Unicode **NFKC** before the policy and before
  hashing or verifying, so that the same password typed on another keyboard or platform gives the
  same bytes (NIST SP 800-63B). A password longer than **256** UTF-16 code units (before or after
  normalisation) or that is not valid Unicode (lone surrogate) is refused **before any hashing**:
  `identity.password.too_long` / `identity.password.invalid_characters` when set, generic
  `invalid_credentials` at sign-in.
- Verification runs on a dedicated bounded pool (max 4 concurrent hashes; excess sign-ins wait
  up to 5 s then `common.rate_limited`) to avoid CPU/memory exhaustion. Every operation that
  hashes (sign-in, create, reset, change) returns `common.rate_limited`, never an exception.
- Unknown logins are verified against a dummy hash (constant-time behaviour). Input that cannot be
  a credential (login longer than 64 characters, password refused above) takes the same dummy-hash
  path **before the user is looked up**, for existing and unknown logins alike.
- Parameters read from a stored hash are bounded (memory ≤ 1 GiB, iterations ≤ 16, parallelism
  ≤ 16, salt ≥ 8 bytes, hash ≥ 16 bytes); a stored hash outside these bounds never verifies.

Policy (`IPasswordPolicy`, settings in §7):

| Rule | Default |
|---|---|
| Minimum length | 12 |
| Composition | ≥ 3 of {lower, upper, digit, symbol}, **or** length ≥ 16 (passphrases) |
| Must not contain login or display name parts (≥ 4 chars), case-insensitive | on |
| Breached list | Embedded list of the 100,000 most common breached passwords (compressed resource), case-insensitive exact match |
| History | Last 5 hashes rejected; only these are kept: every password change deletes the older rows of `password_history` |
| Expiry | Off (NIST guidance); configurable in days |

Errors are returned as field errors on `/password` with codes `identity.password.too_short`,
`…too_long`, `…invalid_characters`, `…too_simple`, `…contains_login`, `…breached`, `…reused`.

## 6. Tokens and sessions

### 6.1 Sign-in (local, part 1)

```csharp
public interface IAuthenticationService
{
    Task<Result<SignInOutcome>> SignInLocalAsync(SignInRequest request, CancellationToken ct);
    Task<Result<TokenPair>> RefreshAsync(string refreshToken, ClientContext client, CancellationToken ct);
    Task<Result> SignOutAsync(SessionId session, CancellationToken ct);
    Task<Result<SignInOutcome>> CompletePasswordChangeAsync(string changeToken, string newPassword, CancellationToken ct);  // Signed, or MfaRequired / MfaEnrolmentRequired (step 8 still owed)
    // part 2 (§10): MFA and step-up
    Task<Result<TokenPair>> VerifyMfaAsync(MfaVerification verification, CancellationToken ct);
    Task<Result<WebAuthnCeremony>> BeginMfaWebAuthnAsync(string mfaToken, ClientContext client, CancellationToken ct);
    Task<Result<TotpEnrolment>> BeginMfaEnrolmentAsync(string enrolmentToken, ClientContext client, CancellationToken ct);
    Task<Result<MfaEnrolmentCompleted>> CompleteMfaEnrolmentAsync(string enrolmentToken, string code, ClientContext client, CancellationToken ct);
    Task<Result<StepUpProof>> StepUpAsync(SessionId session, StepUpRequest request, CancellationToken ct);
    Task<Result<WebAuthnCeremony>> BeginStepUpWebAuthnAsync(SessionId session, CancellationToken ct);
    Result ValidateStepUp(string stepUpToken, SessionId session);
    Task<Result<UnlockOutcome>> UnlockAsync(SessionId session, UnlockRequest request /* Password, Totp? */, CancellationToken ct); // Unlocked | SecondFactorRequired
    // part 2 (T3.07): SignInDirectoryAsync (through SignInLocalAsync when user AuthSource=Directory), OIDC
}
public sealed record MfaVerification(string MfaToken, MfaMethod Method /* Totp | WebAuthn | Recovery */, ClientContext Client, string? Code = null, string? Assertion = null);
public sealed record StepUpRequest(string? Password = null, string? Totp = null, string? Assertion = null);   // exactly one
public sealed record StepUpProof(string StepUpToken, DateTimeOffset ExpiresAt);
public sealed record MfaEnrolmentCompleted(TokenPair Tokens, RecoveryCodes RecoveryCodes);

public sealed record SignInRequest(string Login, string Password, ClientContext Client, string? Reason = null /* break-glass, §11 */);
public sealed record ClientContext(ClientKind Kind, string ClientInstanceId /* random id generated by the client at install, ≤ 64 chars */,
    string? WorkstationId, IPAddress? RemoteIp, string? UserAgent, string? AppVersion,
    string? BrowserOrigin = null /* Origin header of a browser request; set by the API (§12) */,
    bool WorkstationVerified = false /* mTLS endpoint (§12) */, string? WorkstationName = null /* what the client calls it, not verified (§12) */,
    SessionSide Side = SessionSide.Operation /* client-declared; EffectiveSide forces Operation outside Desktop, MNT §5.1-5.2 */);

public abstract record SignInOutcome
{
    public sealed record Signed(TokenPair Tokens, User User) : SignInOutcome;
    public sealed record MfaRequired(string MfaToken /* 5 min, single use */, IReadOnlyList<string> Methods) : SignInOutcome;   // part 2
    public sealed record MfaEnrolmentRequired(string EnrolmentToken /* 10 min, single use */) : SignInOutcome;                // part 2, §10
    public sealed record PasswordChangeRequired(string ChangeToken /* 10 min */) : SignInOutcome;
}

public sealed record TokenPair(string AccessToken, DateTimeOffset AccessExpiresAt, string RefreshToken, DateTimeOffset RefreshExpiresAt, SessionId Session);
```

Sign-in algorithm (a web client the node does not let in, WEB §7, is refused after step 1, whatever the password; also at every refresh):

1. Rate limit per remote IP (`Identity:SignInRatePerIp`, default 20 per minute) and per login
   (10 per minute) → `common.rate_limited`. The limiter's memory is bounded: logins longer than 64
   characters share one bucket and keys without attempt in the window are dropped.
2. Find user; if not found / template / script → dummy hash verify → `identity.signin.invalid_credentials`.
3. If a lockout is active: verify the password anyway; wrong password →
   `identity.signin.invalid_credentials`; correct password → `identity.signin.locked` (args
   `until`). Lockout status is therefore never revealed to someone who does not know the
   password.
4. Verify password; on failure increment failure count (§6.4), audit `signInFailed`, return
   `invalid_credentials`.
   (part 2) Break-glass account (§11): `Reason` missing, blank or > 512 chars →
   `identity.signin.reason_required`; client kind other than desktop → `client_not_allowed`. Both are
   checked only after the correct password, and both are audited (`breakGlassUsed`, denied).
5. Status checks: disabled → `identity.signin.disabled`; expired → `identity.signin.expired`;
   a browser request (`BrowserOrigin` set) with a kind other than Web, or client kind not allowed →
   `identity.signin.client_not_allowed`; workstation not allowed →
   `identity.signin.workstation_not_allowed`; configuration user without a verified workstation while
   `Identity:RequireEnrolledWorkstationForConfiguration` is on → `identity.signin.workstation_not_verified` (§12).
6. `ISessionAdmission` hooks (all must allow): MNT (maintenance), LIC (seats, M7),
   concurrent session limit → errors from the hook (e.g. `maintenance.active`).
7. If `MustChangePassword` → `PasswordChangeRequired`. The change token is 32 random bytes
   (CSPRNG, base64url), kept hashed, **single use**, valid 10 min; a user has one live token (a new
   sign-in replaces it) and every token of the user dies when the password changes. Completing the
   change repeats steps 5 and 6 (the account may have been disabled meanwhile) and requires
   `MustChangePassword` to be still set; a refused new password does not consume the token.
8. (part 2) If MFA is required (§10, never for break-glass): a method is enrolled → `MfaRequired`
   (token 5 min); nothing enrolled → `MfaEnrolmentRequired` (token 10 min). No session or token of
   any other kind exists until the factor is presented. The tokens of steps 7 and 8 are 32 CSPRNG
   bytes (base64url), kept as SHA-256 only, **single use**, **bound to the client** (kind and
   instance id), one live token per user and kind (a new sign-in replaces it); they are neither
   JWTs nor refresh tokens and no other endpoint accepts them. Completing step 7 or 8 runs steps 5
   and 6 again (the account may have changed meanwhile) and, after a password change, step 8.
9. Create session and tokens; reset failure count; update `LastSignInAt`; audit `signedIn`
   (details: client kind, session, method `password` | `mfa:totp` | `mfa:webauthn` | `mfa:recovery` |
   `mfa:totp-enrolment` | `password-change`).

### 6.2 Access token (JWT, ES256)

| Claim | Value |
|---|---|
| `iss` | `urn:watchpoint:site:<siteId>` (`Site:Id` of the node settings, HST §4; T1.18s) |
| `aud` | `watchpoint` |
| `sub` | user id |
| `sid` | session id |
| `ck` | client kind (`desktop`, `web`, `mobile`, `api`) |
| `wks` | workstation id, from the certificate (§12; omitted otherwise) |
| `wkv` | `true` when the workstation proved its certificate (§12; omitted otherwise, UI warning) |
| `wkn` | the name the client gave its workstation, not verified (§12; omitted when none or when `wkv`) |
| `adm` | `true` if administrator (omitted otherwise) |
| `lang` | user language |
| `iat`, `nbf`, `exp` | lifetime `Identity:AccessTokenLifetime` (default 10 min) |
| `jti` | random id |

- `exp` is never later than the end of the session (`Session.ExpiresAt`).
- Signing keys: ECDSA P-256 keys in a **key ring** (`SigningKeyRing`) stored as bootstrap
  secrets `identity.jwt.<kid>` (PKCS#8; so every node of a cluster can validate with the same
  keys, M9) and listed in the bootstrap secret `identity.jwt.index` (JSON: kid, created, end of
  signing — the bootstrap store cannot enumerate names). `kid` header (16 hex chars, CSPRNG);
  rotation every 30 days; previous key kept 1 day for validation. An explicit rotation (key
  compromise) stops the previous keys signing at once; they validate for 1 more day.
- The ring is **loaded from the store** at first use and when a token carries an unknown `kid`
  (at most one reload per 30 s), so tokens stay valid over a restart and a key created by another
  node is found. **Fail closed**: a key that cannot be stored is not used, and an index or key
  that cannot be read is an error — never a silent new ring. (Two nodes rotating in the same
  instant can still overwrite each other's index entry; CLU serialises rotation with a lease, M9.)
- Validation (API middleware): **algorithm pinned to ES256** (`none`, HMAC and any other
  algorithm are refused whatever the key), the key is the ring key named by `kid` (no `kid` → no
  key), signature, `iss`, `aud`, `exp` required, lifetime (clock skew 30 s), `ck` must be a known
  client kind, and the session is **not revoked** (in-memory revocation set, checked per request — O(1)).
  The set is **loaded from the `sessions` table at start-up** (sessions not yet ended; no token is checked
  before, §4), so a revocation survives a restart.
- **Revocations of other nodes** (T9.02f): the `sessions` table is the only source; nothing goes over NATS. In a
  cluster every node reads **every 2 s** the rows created or revoked since its last successful read, from
  5 minutes before it (rows committed later than the time they carry). So a read covers all that was missed, however
  long the node could not read. `changed_at` is written and compared with the **clock of the database**: the clocks
  of the nodes do not matter. A session revoked on one node is refused on all within about 2 s, and its live
  connections close. A **refresh** asks the table itself, and `RevokeWhereAsync` reads it before it chooses. A
  single node makes every revocation itself and reads once.
- **A node of a cluster that cannot read the table for 60 s** cannot know who was revoked (log 2752, error
  `identity.sessions.unconfirmed`, 503). It goes on showing the operation side and refuses all else: every change,
  command, configuration and administration request, step-up, refresh, and new live subscriptions beyond the
  operation side. Reads of the operation side (`.OperationRead()`, API §4) and open live connections go on until the
  access token ends (10 min by default). *Reason:* this is a supervision product, and an outage of the database is
  when operators need their screens (the health dashboard among them: it explains the outage; it still needs
  `admin.health.view`, and its thresholds and diagnostic bundle are refused); a revoked session on a cut-off node
  can look for one token lifetime at most, and never act. The live topic `popups` (UIO §9.2) is among the reads: it shows an alarm to whoever may see it, and changes nothing; so is what an automation shows somebody (`automation-screens`, AUT §7.9). 60 s lets a failover of the database pass unnoticed. The node recovers with the first read
  (log 2753); clients keep their session, because a refresh that fails with 5xx does not end it.
- A refused token gives `identity.token.invalid` (or `expired` / `revoked`) **without detail**:
  the reason is not returned to the caller.
- Rights are **not** in the token (they can change at any time); RGT evaluates per request.

### 6.3 Refresh tokens and sessions

- Refresh token: 32 random bytes, base64url, given to the client; the server stores
  `SHA-256(token)` only. Lifetime: sliding `Identity:RefreshIdleLifetime` (default 12 h),
  absolute `SessionPolicy.MaxSessionLength` (default 7 days desktop/mobile, 12 h web).
- **Rotation**: each refresh returns a new refresh token and invalidates the previous one. Reuse
  of an already-rotated token → the **whole session is revoked** (theft detection), audit
  `identity.tokenTheftDetected` (once for a session, AUD §4.1; log 2713), except in the two cases below.
- Rotation is **atomic**: of several concurrent refreshes with the same token exactly one
  rotates. In one process a per-token gate serialises them; between nodes `rotated_at` is an
  optimistic concurrency token, also of the successor that ends (next item).
- **The same moment** (T1.20g): another refresh of the same `ClientInstanceId` and kind with that token, at most 10 s after
  its rotation while the successor is unused, or a race lost between nodes, → 409 `identity.refresh.superseded`: no token is
  given and nothing is revoked.
- A client that **starts** in that moment (a desktop opened again, a page loaded again) asks again every 2 s for 12 s and says
  that it is connecting; the sign-in form comes only after that (UIO §4.2).
- **A lost answer** (T1.20g): the node rotated the token and the client did not get the new one. After those 10 s the token of
  before is taken again, for every client kind, only when all of this holds: its direct successor is the newest token of the
  session and was never used; same `ClientInstanceId` and kind; the session is alive, and the user and admission checks pass as
  at any refresh; the token of before has not passed its own end. In one transaction the unused successor ends and a new one is
  given; audit `identity.refreshRepeated` (Normal). Everything else is a reuse, also the successor that ended when it is
  presented later. The state is in the database (a token and its successor are read in one
  statement), so every node answers the same.
- Every answer with tokens has `idleLock { seconds, password }`: when the client locks its screen (`SessionPolicy.IdleLock`; `seconds: null` = never), and whether the person has a password
  at this site (local or directory account). The node does not enforce the lock; an open client goes on refreshing while nobody is there (UIO §4.2.1).
- A refresh token never expires after the end of its session.
- **Order of a refresh**: (1) the token is validated and claimed (reuse, expiry, session, binding);
  (2) the user and admission checks run; (3) the token is rotated only if they pass. A user who
  can no longer sign in (deleted, kind Template/Script → `identity.refresh.invalid`; disabled →
  `identity.signin.disabled`; expired → `identity.signin.expired`) loses the **session**. A
  refusal by an `ISessionAdmission` hook (maintenance, seats) is temporary: nothing is rotated or
  revoked and the same token works once the hook allows. Reuse is detected in step 1, before any
  hook is called.
- **Clients**: only an answer that says no ends the session. Without an answer (also none within 30 s), or after 408, 429, 5xx or
  `identity.refresh.superseded`, the client keeps the session and its stored token, and tries again (UIC §5, §6; T1.20f).
- Binding: refresh requires the same `ClientInstanceId` and client kind as the session; a browser
  request (`BrowserOrigin`) can only refresh a Web session (`identity.refresh.invalid`, nothing
  rotated or revoked).
- **Web client**: the refresh token is only in the cookie `__Host-wp_rt` (HttpOnly, Secure,
  SameSite=Strict, Path `/`, which the prefix requires); every answer has `refreshToken: null`.
  Other clients receive it in the response body and store it in OS secure storage.
  - The cookie ends with the browser session; the server's lifetimes above apply as well.
  - Only `POST /auth/refresh` with `clientKind=web` reads it, and takes no token from the body
    (`common.validation.failed`); for other client kinds the cookie is ignored. No other endpoint
    accepts it as proof of who somebody is (X-API-IDN-C-003).
  - The cookie `__Host-wp_csrf` (same attributes, readable by the page) holds a value derived from
    the refresh token. A refresh must send it in the header `X-Watchpoint-Csrf`; a missing or
    different value, or a `Sec-Fetch-Site` other than `same-origin`, → 403 `identity.csrf.invalid`,
    and nothing changes. The node needs no knowledge of the address the browser uses.
  - Both cookies are replaced by each refresh, and deleted by the sign-out and by a refresh
    refused with 401. Any other failure leaves them.
  - **Tabs** of a browser share the cookie. The token a web session rotated at most 10 s ago, sent
    again by the same `ClientInstanceId`, → 409 `identity.refresh.superseded`, also when its
    successor was used by then: it gives no token and revokes nothing, and the client comes again
    with the new cookie. From another client instance it is a reuse.
  - The page can read an old `__Host-wp_csrf` for a moment after another tab renewed (WebKit tells a tab late of the new value, also
    behind the lock of WEB §4, and without the lock two tabs cross): the request then goes with the new token and the old value, and
    is refused with `identity.csrf.invalid`, which changes nothing. The client reads the cookie again and comes back every 250 ms,
    five times at most in all; only then, or when the cookie is gone, the refusal counts (#906). The node checks as before.

```csharp
public sealed record Session(SessionId Id, UserId UserId, ClientKind ClientKind, string ClientInstanceId,
    string? WorkstationId, string? RemoteIp, string? UserAgent, string? AppVersion, DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? RevokedReason,
    bool WorkstationVerified = false /* §12 */, string? WorkstationName = null /* not verified, §12 */, SessionSide Side = SessionSide.Operation /* copied from ClientContext.EffectiveSide at sign-in, MNT §5.1 */);

// Session management for the API (part 2): own sessions always; others' need admin.sessions.view / .manage
// (administrators until RGT, through IPermissionSummaryProvider); revocations by someone else are audited Sensitive.
public interface ISessionManagement
{
    Task<Result<IReadOnlyList<Session>>> ListAsync(UserId actor, UserId? forUser, CancellationToken ct);   // identity.session.forbidden
    Task<Result> RevokeAsync(UserId actor, SessionId session, string reason, CancellationToken ct);         // identity.session.not_found / forbidden
}

public interface ISessionRegistry
{
    IReadOnlyList<Session> ListActive(SessionQuery query);
    Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct); // memory, else database (another node’s)
    Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct);
    Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct);
    Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct);   // MNT, rights changes
    bool IsRevoked(SessionId id);
    void Touch(SessionId id);       // last activity, persisted at most every 60 s
}
```

The API hub closes the live streams of a revoked session (API §8.6): at once on the node that revoked it, on the
others with their next read (§6.2). Revoking a session twice keeps the
first instant and reason and tells the hub once. The registry loads the sessions that have not ended
from the database asynchronously when the node starts (retried every second, log 2751; an
asynchronous method used first loads them itself), so `IsRevoked` and `ListActive` never open a
connection (#272), and so `ListActive`, `RevokeWhereAsync` and the concurrent-session
limit also see sessions created before a restart; sessions ended for more than a day leave memory.

`GetAsync` answers a known session from memory, without a database read. A session the node does not know (created
by another node) is read asynchronously and kept (#385); callers check `RevokedAt`, `ExpiresAt` and `IsRevoked` on
what it returns. An unknown id is `identity.session.not_found` and is not remembered; a failed read fails the
request and nothing is remembered. Before the load `GetAsync` is refused like `IsRevoked`.

Automatic revocations: password changed/reset (all sessions of the user except the current one
on self-change), user disabled/deleted/expired, administrator flag removed, kind changed to
Template or Script, refresh token reuse,
maintenance mode (MNT), explicit sign-out.

### 6.4 Lockout

- Failure counter per user in a sliding window of 15 minutes; concurrent failures are all counted
  (the read-modify-write of the counter is serialised).
- At 5 failures: lock for 15 min; each further lock in 24 h doubles the duration (30 min, 1 h…)
  up to 24 h; when the previous lock ended more than 24 h ago the next one starts again at 15 min.
  Unlock: time, or administrator action (`POST /users/{id}/unlock`).
- Wrong second factors (§10), wrong current passwords (§4) and wrong step-up factors (§10) count as
  failures too.
- Lockouts are audited (`identity.accountLocked`, Sensitive) and produce a system event
  `identity.accountLocked { userId, until }` (alarm-able, ALM) through `ISystemEventSink`.
- `ILockoutManager` (`GetStatusAsync`, `UnlockAsync(user, ctx)`): the unlock needs an enabled
  administrator (or the system) → else `identity.user.admin_required`; it clears the lock, the
  failures and the 24 h lock count, and is audited (`identity.accountUnlocked`, Sensitive).

## 7. Settings, API, data (part 1)

### 7.1 Settings

| Key | Default |
|---|---|
| `Identity:AccessTokenLifetime` | `PT10M` |
| `Identity:RefreshIdleLifetime` | `PT12H` |
| `Identity:WebMaxSessionLength` / `DesktopMaxSessionLength` / `MobileMaxSessionLength` | `PT12H` / `P7D` / `P30D` |
| `Identity:SignInRatePerIp` / `SignInRatePerLogin` | 20 / 10 per minute |
| `Identity:Lockout:Threshold` / `Window` / `BaseDuration` / `MaxDuration` | 5 / PT15M / PT15M / P1D |
| `Identity:Password:MinLength` / `History` / `ExpiryDays` | 12 / 5 / 0 |
| `Identity:BootstrapAdmin:Login` | `admin` |
| `Identity:BootstrapAdmin:PasswordEnv` | `WATCHPOINT_BOOTSTRAP_ADMIN_PASSWORD` |
| `Identity:Mfa:RequireFor` (§10) | `administrators` |
| `Identity:WebAuthn:RpId` / `Origins` (§10) | empty (WebAuthn disabled) / empty |
| `Identity:RequireEnrolledWorkstationForConfiguration` (§12) | `false` |

Binding (T1.18s, `IdentitySettings.Bind`): the host binds the `Identity` section at start-up and
**fails fast** (`InvalidSettingsException` → log `HST1101`, exit code 78, HST §4) when a value is
invalid, so a setting can never silently fall back to a default the operator did not choose.
Durations are ISO 8601 (`PT10M`, `P7D`). Every problem is reported at once (field errors
`identity.settings.invalid`, path = key, codes and keys only, never values). Rules:

| Key | Valid |
|---|---|
| `AccessTokenLifetime` | PT1M–PT1H |
| `RefreshIdleLifetime` | PT5M–P30D |
| `*MaxSessionLength` | PT5M–P365D |
| `SignInRatePerIp`, `SignInRatePerLogin` | 1–100000 |
| `Lockout:Threshold` | 1–100 |
| `Lockout:Window`, `Lockout:BaseDuration` | PT1M–P1D |
| `Lockout:MaxDuration` | PT1M–P30D and ≥ `BaseDuration` |
| `Password:MinLength` / `History` / `ExpiryDays` | 8–256 / 0–24 / 0–3650 |
| `BootstrapAdmin:Login` | rule U1 |
| `BootstrapAdmin:PasswordEnv` | `^[A-Za-z_][A-Za-z0-9_]*$`, ≤ 128 |
| `Mfa:RequireFor` | `none`, `administrators`, `configurationUsers`, `everyone` |
| `WebAuthn:RpId` | host name (never an IP address); when set, `Origins` is required: `https://host[:port]` on the RP id or a subdomain of it |
| any other key under `Identity` | refused (`identity.settings.unknown_key`): a misspelt key would otherwise keep the default |

The token issuer is `urn:watchpoint:site:<Site:Id>` (§6.2): `Site:Id` is a node setting (HST §4)
generated at first start and written back to `watchpoint.json`, shared by every node of a site
(copied by `wpctl cluster join`, M9). The module refuses to start without it.

**Bootstrap administrator** (startup phase `Configuration`): if no Person administrator exists,
create `admin` with the password from the environment variable (Production). If the variable
is absent, the node still starts (supervision of connections works) but logs 2701 Critical
("no administrator; run `wpctl reset-admin`"); nobody can sign in until the command is run.
Development: the dev seed creates users (HST §9).
The created admin has `MustChangePassword = true` in Production.
The administrator is created **once**: later starts never change the account or its password. If
the creation fails (e.g. the password of the variable does not meet the policy) the node logs 2702
(error code only, never the password) and 2701.

### 7.2 API

| Method and path | Auth | Description |
|---|---|---|
| `POST /api/v1/auth/sign-in` | anonymous | Body `{ login, password, clientKind, clientInstanceId, workstationId?, side?, workstationName? }` (`workstationName`: §12) (`side`: `operation` default, or `configuration` — Desktop only, ignored otherwise, MNT §5.1-5.2) → `200 { accessToken, accessExpiresAt, refreshToken?, refreshExpiresAt, sessionId, user }` or `200 { "next": "mfa", mfaToken, methods }` or `200 { "next": "changePassword", changeToken }`; errors 401 with codes |
| `POST /api/v1/auth/refresh` | refresh token (body; web: cookie, §6.3) | Body also takes `side?` (re-declared each refresh, same rules) → new pair, with `user` like every answer that gives tokens |
| `POST /api/v1/auth/sign-out` | access token | Revokes the current session |
| `POST /api/v1/auth/change-password` | access token or `changeToken` | `{ current?, new }` |
| `GET /api/v1/auth/me` | access token | Current user, session, `idleLock`, effective permissions summary (RGT, M3) |
| `GET /api/v1/users`, `GET /api/v1/users/{id}` | `config.users.view` (M1: administrator) | User JSON (below); the detail adds `mfaEnrolled` and an `ETag` (T3.14) |
| `POST /api/v1/users`, `PATCH /api/v1/users/{id}`, `DELETE /api/v1/users/{id}` | `config.users.edit` (M1: administrator) | Create: user JSON fields plus `login` and `displayName` (required), `password?`, `mustChangePassword?`; `kind` `person` (default), `template` or `script`; a script user also needs `config.rights.edit` and takes no `password` and no `authSource` but `none` → `201` with `Location` and `ETag`. PATCH (If-Match): a field left out keeps its value, `null` clears `email`, `phone`, `timeZone`, `validFrom`, `validUntil` (`UserClearFields`); `login` and unknown fields → field error `/<name>`; `timeZone` must be a known zone; `validUntil` after `validFrom`; `sessionPolicy` minimums 0 / 1 / 1 (T3.14). PATCH and DELETE of an administrator or break-glass account, and a PATCH of another user's `authSource`, `externalId` or `externalProvider`, need an administrator (U8, U9: `403 identity.user.admin_required`) |
| `POST /api/v1/users/{id}/password` | `config.users.edit`, and an administrator for another user (U9) | Admin reset `{ password, mustChange }` (`mustChange` defaults to `true`; empty password → field `/password`) → `204`; a non-administrator → `403 identity.user.admin_required` |
| `POST /api/v1/users/{id}/unlock` | `config.users.edit` | `204`; unknown user `404` |
| `GET /api/v1/sessions?user=` or `?all=true` | access token; other users' sessions `admin.sessions.view` | Active sessions (`ISessionManagement`): neither → the caller's, `user` → that user's, `all=true` → every user's (both → field `/query/all`); each item has `side` (`operation` \| `configuration`, MNT §5) (T3.14) |
| `DELETE /api/v1/sessions/{id}?reason=` | access token; other users' sessions `admin.sessions.manage` | Revoke (audited with `reason`, at most 500 characters → else field `/query/reason`; none → `api`) (T3.14) |
| `POST /api/v1/auth/mfa/verify` | `mfaToken` | `{ mfaToken, method, clientKind, clientInstanceId, code? \| assertion? }` → tokens (§10) |
| `POST /api/v1/auth/mfa/webauthn/options` | `mfaToken` | Assertion options for the pending sign-in |
| `POST /api/v1/auth/mfa/enrol/totp`, `…/enrol/totp/confirm` | `enrolmentToken` | Enrolment when `next = "mfaEnrolment"` (§10); confirm → tokens + recovery codes |
| `POST /api/v1/auth/mfa/totp/enroll`, `…/totp/confirm`, `…/recovery-codes`, `…/webauthn/register`, `…/webauthn/register/complete`, `DELETE …/webauthn/{id}` | access token | Self-service MFA (`IMfaService`) |
| `POST /api/v1/users/{id}/mfa/reset` | `config.users.edit` (M1: administrator) | Administrator reset (audited) → `204`; unknown user `404` |
| `POST /api/v1/auth/unlock` | access token | Body `{ password, totp? }`: the person of the session is at its locked screen (§10) → `{ unlocked, next: null \| "totp" }`; `identity.stepup.invalid`, `identity.signin.locked` |
| `POST /api/v1/auth/step-up`, `…/step-up/webauthn/options` | access token | Step-up proof for critical commands (§10) |
| `GET /api/v1/users/{id}/lockout` | `config.users.view` | Lockout state (`ILockoutManager`): `{ lockedUntil, recentFailures, lockCount24h }`, zeros and `null` when never failed |
| `GET /api/v1/auth/oidc/providers` | anonymous | Enabled OIDC providers `[{ id, name }]` (sign-in buttons) |
| `GET /api/v1/auth/oidc/{providerId}/start?clientKind=&clientInstanceId=&redirect=&workstationId?&side?` | anonymous | `302` to the IdP (§9); bad `redirect` → field `/redirect`; API clients `identity.signin.client_not_allowed` |
| `GET /api/v1/auth/oidc/callback?code=&state=` (or `error=`) | anonymous (state) | `302` to the client redirect with `exchangeCode`, or with `error=<code>`; no valid state → `401 identity.oidc.state_invalid` |
| `POST /api/v1/auth/oidc/exchange` | `exchangeCode` | `{ exchangeCode, clientKind, clientInstanceId, workstationId?, side?, workstationName? }` → same answer as sign-in |
| `GET /api/v1/identity-providers`, `GET …/{id}` | `config.users.view` | Providers (LDAP, OIDC); `hasSecret` only, never the secret |
| `POST /api/v1/identity-providers`, `PUT …/{id}` (If-Match), `DELETE …/{id}` | `config.users.edit` and administrator | Body `{ name, kind, enabled, order, provisioning, mappings, ldap \| oidc, secret? }`; on PUT `secret` omitted keeps it (for the same target, §8.1), `""` removes it; delete also removes the account links |
| `POST /api/v1/identity-providers/test` | `config.users.edit` and administrator | Body `{ id?, provider, login? }` with `provider` as above → `{ passed, servers: [{ address, steps: [{ step, outcome, reason? }] }], person? }` (§8.1); 10 a minute for each user, else `common.rate_limited` |

User JSON (T3.14): `{ id, login, displayName, email, phone, language, timeZone, kind (person | template), enabled, administrator, authSource (local | directory | oidc | none), externalProvider, validFrom, validUntil, allowedClients (sorted), allowedWorkstations, sessionPolicy { maxConcurrentSessions, idleLockMinutes (0 = never, else 1 or more), maxSessionLengthMinutes }, mfa (inherit | required | notRequired), mfaEnrolled (detail only, else null), mustChangePassword, passwordChangedAt, lastSignInAt, notes, version }`. The sign-in and `me` answers keep their shorter user object. User JSON never contains password hashes, TOTP secrets or recovery codes.

### 7.3 Data (`wp_identity` schema)

| Table | Key columns |
|---|---|
| `users` | id, login, login_norm (lower, unique where deleted_at is null), display_name, email, phone, language, time_zone, kind, enabled, administrator, auth_source, external_id, external_provider, valid_from, valid_until, allowed_clients text (JSON array), allowed_workstations text (JSON array), session_policy jsonb, mfa_policy varchar(32), password_hash null, password_changed_at, must_change_password, last_sign_in_at, notes, deleted_at null, row_version, created_at, updated_at |
| `password_history` | user_id, hash, created_at (keep last N) |
| `sessions` | id, user_id, client_kind, client_instance_id, workstation_id, remote_ip, user_agent, app_version, created_at, last_activity_at, expires_at, revoked_at, revoked_reason, workstation_verified (T3.08), side (T9.02f; null in older rows = operation), changed_at (T9.02f; created or revoked, clock of the database, indexed), workstation_name null (T3.16d) |
| `refresh_tokens` | token_hash (PK), session_id, created_at, expires_at, rotated_at null, replaced_by_hash null |
| `lockouts` | user_id, failures jsonb (timestamps), locked_until null, lock_count_24h |
| `mfa_totp` (T3.08) | user_id (PK), secret_id (vault secret, never the secret), created_at, confirmed_at null, last_used_step (concurrency token) |
| `mfa_recovery_codes` (T3.08) | id, user_id, hash (Argon2id), created_at, used_at null (concurrency token) |
| `webauthn_credentials` (T3.08) | id, user_id, credential_id (unique), public_key, sign_count (concurrency token), transports, name, aaguid, created_at, last_used_at |
| `identity_providers` (T3.07) | id, name, kind, enabled, sort_order, provisioning, mappings jsonb, settings jsonb (the `ldap` or `oidc` object), secret_id null (vault), row_version, created_at, updated_at |
| `external_identities` (T3.07) | id, provider_id, external_id (≤ 512; unique with provider_id), user_id, mapped_groups jsonb (user groups this provider's mappings put the user in), created_at, last_sign_in_at |
| `workstations` (T3.16b) | id, name, os, os_version, shell_version, client_instance_id, enrolled_at, enrolled_by (user id), last_seen_at, certificate_serial (hex), certificate_not_after, revoked_at null, revoked_by null |
| `workstation_enrolment_codes` (T3.16b) | code_hash (PK, SHA-256 of the canonical code), name, created_by, created_at, expires_at, used_at null, workstation_id null |

## 8. Directory sign-in — LDAP / Active Directory (part 2, T3.07)

Providers (`identity_providers`, `IIdentityProviderStore`; API §7.2, edited by administrators only —
`identity.user.admin_required` — and audited `identity.providerChanged`, never with the secret). Kind `ldap`:

| Field | Example / rule |
|---|---|
| `servers` | `["ldaps://dc1.corp.local:636", "ldaps://dc2.corp.local:636"]` (tried in order; the scheme must match `tls`: `ldaps://` for `ldaps`, `ldap://` otherwise) |
| `tls` | `ldaps` \| `startTls` \| `none` (`none` only with `allowInsecure: true`, else `identity.provider.insecure_transport`) |
| `caCertificatePem`, `certificatePin` | optional: trust only this CA (PEM, else the system store); pin = base64 SHA-256 of the server's SubjectPublicKeyInfo, checked in addition. The host name always has to match (`identity.provider.certificate_invalid` for a bad PEM or pin) |
| `bindDn` + bind password (provider secret, required) | service account for searches |
| `userSearchBase`, `userFilter` | `OU=Users,DC=corp,DC=local`, `(&(objectClass=user)(sAMAccountName={login}))` — must contain `{login}`, replaced by the login escaped per RFC 4515; the filter is parsed when saved |
| `attributes` | `displayName`, `email` (`mail`), `phone` (`telephoneNumber`), `language` (`preferredLanguage`), `uniqueId` (`objectGUID`) |
| `groupMembership` | `memberOf` (attribute of the user) \| `nestedMemberOf` (AD: groups whose `member:1.2.840.113556.1.4.1941:=<user DN>`) \| `groupSearch` (`groupSearchBase` + `groupFilter` with `{dn}`, e.g. OpenLDAP `(member={dn})`) |
| `mappings` | `[{ group, templateUserId?, userGroupIds[] }]`: `group` is a DN (compared normalised: case-insensitive, RDN spacing ignored); at least a template or a group (`identity.provider.mapping_empty`); the template must be a Template user (`identity.provider.template_invalid`) |
| `provisioning` | `jit` (create the user at the first successful sign-in) \| `existingOnly` (no account → generic `invalid_credentials`) |
| `enabled`, `order` | disabled providers are ignored; providers are tried by `order` |

The LDAP client is managed code (BER via System.Formats.Asn1): simple bind, search, StartTLS, unbind; certificate checks
through `SslStream` on every OS, without TLS session resumption (a resumed session would skip the CA / pin check after
the provider changed). Timeouts: connect 5 s, each operation 10 s; responses over 4 MiB are refused.

Flow — directory users sign in through `POST /api/v1/auth/sign-in` like local users:

1. Login known and `AuthSource = Directory` → its provider (`ExternalProvider` = provider id). Login unknown and at least
   one enabled LDAP provider → the providers in order. Local accounts never go to the directory and directory accounts
   never use a local password. An empty password is refused before any bind (unauthenticated bind).
2. Per server: TLS, service bind (secret from the vault, purpose `ldap-bind`), user search (size limit 2: no entry → next
   provider, two entries → refused as ambiguous), groups, then bind as the user DN with the given password (validates it;
   never stored). A transport failure moves to the next server (log 2761); no server reachable, or a search for the groups
   that fails (which is not "in no group") → `identity.directory.unavailable` (break-glass stays possible: it is a local account, §11).
3. Account (`ExternalAccountProvisioner`, same for OIDC): found by its link (`external_identities`: provider + external id
   = `objectGUID`, else `entryUUID`-style text attribute, else the normalised DN), else by login if that account belongs
   to the provider (same `AuthSource`, `ExternalProvider` = provider id, external id empty or equal) — then linked. A local
   account or another provider's account with the same login is **never taken over**: `identity.external.account_conflict`
   (log 2764). Otherwise JIT creates a `Person` (`AuthSource=Directory`, no password). Display name, e-mail, phone and
   language (`fr-FR` → `fr` when supported) are refreshed from the directory at every sign-in.
4. Mappings: the template of the **first** matching mapping (list order) is applied by RGT through the rights-copy engine
   with source `DirectoryMapping(provider, group, template)`, and the user groups of **every** matching mapping are added.
   **What a mapping gave follows the mapping:** at each sign-in the grants with that source and the user groups
   (`external_identities.mapped_groups`) that the mappings of now do not give are taken away, whether the user left the
   directory group, the mapping or its template changed, the template was deleted (logged as well: a mapping names it
   still), or the user came from another provider. Grants from elsewhere stay. When a provider is deleted its users lose at once what its mappings gave. When the directory says that it named
   the groups only in part (more than 1000 found, `memberOf;range=` of Active Directory, `_claim_names` or `hasgroups` in
   a token of Entra ID), rights are added and nothing is taken away. Applied through the hook `IDirectoryMappingTarget`
   (RGT); a failure is logged (2762) and does not block the sign-in.
5. Continue §6.1 from step 5 (status, admission, MFA, session). A wrong password on a known directory account counts for
   the lockout like a local one.

Directory and OIDC accounts refuse local password operations (`identity.user.external_account`: initial password, admin
reset, own change); switching an account to a non-local source clears its password hash.

### 8.1 Test of a provider, and where its secret goes

`IIdentityProviderTester.TestAsync(id?, draft, secret?, login?)` tries settings before or after they are saved. It uses the client, the checks of
addresses and certificates and the searches of a sign-in, so that it does not pass where a sign-in fails. It changes nothing: no account, no
session, no password of a person is asked for.

- LDAP, for **each** server (10 s each): `connect` (with encryption and certificate), `account` (bind of the service account), `users` (the base is
  there and may be searched), and with a login `person`: one entry, and its groups. The answer then has the name, e-mail, telephone, the groups
  (100 at most, and how many there are) and the positions of the mappings that match.
- OpenID Connect: `discovery` (the description, for this issuer and with allowed endpoints), `keys` (a signing key), `client` (always not checked:
  whether the provider knows the client shows only at a sign-in).
- A step is `passed`, `failed` or `notChecked` (every step after one that failed). A failure has a code and never a text of the server:
  `unreachable`, `timeout`, `certificate`, `refused`, `credentials`, `baseUnknown`, `notFound`, `ambiguous`, `invalidAnswer`.

**A stored secret is used only with the target it was stored with**: the same servers or fewer, `tls`, `allowInsecure`, CA, pin and `bindDn`; the
same `issuer`, `clientId` and `allowInsecureHttp`. With another one the secret is asked for again (`/secret`, `common.value.required`): in a test, a
`PUT` and a publish.

## 9. OpenID Connect sign-in (part 2, T3.07)

Provider kind `oidc`: `issuer` (https; http only with `allowInsecureHttp`, for development), `clientId`, `confidentialClient`
(client secret in the vault, sent as `client_secret_basic`, required then and refused for a public client), `scopes`
(default `openid profile email`; must contain `openid`), `claims` (`login`: ordered list, default `preferred_username`,
`upn`, `email` — the first value that is a valid login U1 is used; `displayName` ← `name`; `email` ← `email`; `groups` ←
optional claim name, array or single string, compared exactly), `callbackUrl` (optional; default derived from the
request: `<scheme>://<host>/api/v1/auth/oidc/callback`), mappings and provisioning as §8 (`AuthSource=Oidc`, external
id = `sub`, ≤ 255 characters).

Flow (authorization code + PKCE S256, `state` and `nonce`; API §7.2):

1. `GET /api/v1/auth/oidc/{providerId}/start?clientKind=&clientInstanceId=&redirect=` → state, nonce and PKCE verifier
   from the CSPRNG (32 bytes, base64url); the state (10 min, single use, kept hashed in node memory, at most 10 000
   pending) holds the verifier, nonce, client context and redirect → `302` to the authorization endpoint (its own query
   is kept). `redirect` must be exactly: desktop `http://127.0.0.1:<1–65535>/callback` (RFC 8252 loopback, Electron main
   process; not `localhost`, not `[::1]`), web `/app/web/auth/callback` (same origin as the node; a page of the web client), mobile
   `watchpoint://auth/callback`; API clients cannot use OIDC.
2. `GET /api/v1/auth/oidc/callback?code=&state=` → the state is taken (gone even on failure); IdP `error` →
   `identity.oidc.provider_error`; the code is redeemed at the token endpoint (verifier, redirect URI, client id; 10 s,
   1 MiB, no redirects followed); the ID token is validated: signature with a JWKS key (RSA or EC with `use` = `sig` only;
   symmetric keys ignored; algorithms RS/PS/ES 256–512, never `none` or HMAC; an unknown `kid` refetches the JWKS at most
   every 30 s), `iss`, `aud`, `azp` (must be the client id when present or when there are several audiences), `exp`/`nbf`
   (30 s skew), `nonce` (constant-time), `sub`. Discovery is cached 1 h and its `issuer` must equal the configured one
   (mix-up). Then claims → account (§8 step 3), mappings (§8 step 4), §6.1 steps 5–6 → `302` to the client redirect with
   `exchangeCode` (60 s, single use), or with `error=<code>` (`provider_error`, `token_invalid`, `account_conflict`,
   `identity.signin.*`).
3. `POST /api/v1/auth/oidc/exchange { exchangeCode, clientKind, clientInstanceId }` → the code is bound to the client kind
   and instance that started the flow (another client burns it: `state_invalid`); §6.1 steps 5–9 run again → tokens (or
   `next: "mfa"` like a password sign-in).

State and exchange codes live in the memory of the node that issued them: behind a load balancer, start, callback and
exchange of one sign-in must reach the same node (session affinity). SAML is supported through an OIDC broker (e.g.
Keycloak) — no SAML code in Watchpoint.

## 10. MFA (part 2, T3.08)

- **Policy** (`IMfaService.IsRequiredAsync`): effective MFA requirement = user `Mfa` (`Required`/`NotRequired`),
  else site policy (`Identity:Mfa:RequireFor` = `none` | `administrators` | `configurationUsers` | `everyone`;
  default `administrators`). "configurationUsers" = administrators and users holding any `config.*`
  permission (`IPermissionSummaryProvider`, RGT; until RGT exists administrators hold `*` and nobody
  else holds anything). The break-glass account never requires MFA (§11).
- **Enrolment**: `EnrollTotpAsync` → secret (20 bytes from the CSPRNG, base32) + `otpauth://totp/Watchpoint:<login>?secret=…&issuer=Watchpoint&algorithm=SHA1&digits=6&period=30`
  (QR shown by the client); the secret is **stored in the vault** (`identity.totp.<userId>`, owner
  `Identity` / entity = user; the row `mfa_totp` holds the secret id only) and returned once; a pending
  enrolment is replaced (old secret deleted), a confirmed one needs a reset first
  (`identity.mfa.already_enrolled`); without a vault enrolment is refused (`identity.mfa.vault_unavailable`),
  never stored in the database. `ConfirmTotpAsync { code }` activates only with a valid code
  (`identity.mfa.code_invalid` otherwise) and returns **10 recovery codes** (10 chars from an alphabet
  without look-alikes, shown once as `XXXXX-XXXXX`; stored Argon2id-hashed; single use; `used_at` is a
  concurrency token; `RegenerateRecoveryCodesAsync` invalidates the old ones).
- **MFA required, nothing enrolled**: the sign-in returns `MfaEnrolmentRequired(enrolmentToken)`; the
  token (10 min, single use, bound to the client) allows only `BeginMfaEnrolmentAsync` (secret + URI)
  and `CompleteMfaEnrolmentAsync(code)`, which confirms, runs steps 5–6 again and signs in, returning
  the tokens and the recovery codes. A wrong code counts as a sign-in failure; five invalidate the token.
- **TOTP**: RFC 6238, HMAC-SHA1, 6 digits, 30 s, window ±1 step; every candidate step is computed and
  compared in **constant time**; a code is accepted once: the last accepted step is stored
  (`last_used_step`, concurrency token, so two nodes cannot accept the same code) and any code of that
  step or an earlier one is a replay. Verifications of one user are serialised in the process.
- **WebAuthn / passkeys**: registration and assertion ceremonies with Fido2NetLib; RP id = site host
  name (`Identity:WebAuthn:RpId`, §7.1), allowed origins `Identity:WebAuthn:Origins` (both verified
  by the library together with the challenge and the signature; without `RpId` → `identity.webauthn.not_configured`);
  attestation `none`, user verification preferred; challenges are **single use**, bound to the user and the
  ceremony kind, and expire after 5 min (TimeProvider); the **signature counter must grow** (a lower or
  equal counter = cloned authenticator → refused; the stored counter is a concurrency token); credentials
  stored (`webauthn_credentials`: id, public key, sign count, transports, name, aaguid, created_at,
  last_used_at). Every refusal is `identity.webauthn.invalid` / `identity.signin.mfa_invalid` without detail.
- **Sign-in**: `MfaRequired(mfaToken, methods)` outcome (methods: `totp`, `webauthn`, `recovery`) →
  `VerifyMfaAsync { mfaToken, method: "totp" | "webauthn" | "recovery", client, code? | assertion? }` →
  tokens (`BeginMfaWebAuthnAsync` gives the assertion options first). The token is single use, 5 min,
  bound to the client that started the sign-in (another client → `mfa_invalid`, no consumption).
  A wrong factor → `identity.signin.mfa_invalid`, counted as a sign-in failure for the lockout (§6.4)
  and audited (`mfaVerifyFailed`); **5 wrong codes → mfaToken invalidated** (log 2743). The token is
  not a refresh token, not a JWT and not a change token: refresh, token validation and the password
  change flow refuse it. Steps 5 and 6 run again when the factor is accepted (a user disabled
  meanwhile is refused).
- **Re-authentication** for critical commands (CMD constraint): `StepUpAsync(session, { password? | totp? | assertion? })`
  (exactly one factor; `BeginStepUpWebAuthnAsync` for the options) → `StepUpProof(stepUpToken, 5 min)`
  bound to the session; `ValidateStepUp(token, session)` is passed with the command and fails
  (`identity.stepup.required`) for another session, after 5 min or once the session is revoked. A
  wrong password or factor is `identity.stepup.invalid` and counts for the lockout (a stolen session
  gives no free guesses). Audited `identity.stepUp`. The password of a directory account is asked of its directory (§8); a directory that does not
  answer is `identity.directory.unavailable` and no wrong password.
- **Unlock of a locked screen** (UIO §4.2.1): `UnlockAsync(session, { password, totp? })`. The password as above, then the second factor when the person
  needs one (§10): without `totp` the answer is `SecondFactorRequired`, only after the right password. It gives **no** token and no proof: it opens the
  screen and nothing else, and adds no session. Wrong answers count as at the sign-in: the same lockout, the same rate per login. Audited
  `identity.unlock` (success and failure).
- **Reset**: `ResetAsync(user, ctx)` by an enabled administrator removes the TOTP secret (vault), the
  recovery codes and the WebAuthn credentials (audited `identity.mfaReset`, Sensitive; log 2741;
  notification to the user by e-mail when NOT exists). A non-administrator is refused
  (`identity.user.admin_required`, audited as denied).
- `ICurrentUserService.GetAsync(claims)` resolves `GET /auth/me`: user, session, permissions summary
  (RGT hook) and MFA status; refused when the session is revoked or expired.

## 11. Break-glass access (part 2, T3.08)

- One user of kind `BreakGlass` (login `breakglass`), created by the setup wizard (DEP) with a
  long random password printed once for sealed storage; local authentication only; MFA not
  required (it must work when everything else fails).
- Rules enforced by `IUserDirectory` (nothing about this account changes silently):
  - the login `breakglass` is reserved for the kind and the kind requires that login
    (`identity.breakglass.invalid`, field `/login` or `/kind`); `AuthSource` must be `Local`;
  - at most one non-deleted break-glass account (`identity.breakglass.exists` / `login_taken`);
  - it is always an **administrator** (U5 applies: the system or an enabled administrator creates it),
    `MustChangePassword` is forced off and `Mfa` to `NotRequired`; updates cannot change its kind,
    administrator flag, authentication source or MFA policy, and no other account becomes break-glass;
  - creating, re-enabling and resetting the password of the account are **critical audit records**
    (`identity.breakGlassAccountChanged`, action `created` | `enabled` | `passwordReset`) and log 2731.
- Sign-in requires a `reason` field (1–512 chars, checked after the password; §6.1 step 4);
  produces audit `breakGlassUsed` (critical, with the reason, client, IP and session), a system event
  `identity.breakGlassUsed` (alarm-able, default rule Critical), log 2730, and a notification to
  administrators when possible. A refused attempt (no reason, wrong client) is audited as denied.
- Sessions limited to 2 hours (access and refresh tokens never outlive it), client kind desktop only.
  Rate limits and the lockout apply as to any account; the enrolled-workstation requirement of §12
  does not (it must work when the certificate infrastructure is what failed).

## 12. Client kind binding and session admission (part 2, T3.08)

- `ck` claim is set from the sign-in `clientKind`. The API does not derive the kind from an `Origin` header: the
  page of the desktop client comes from the node too, and its requests carry one (`ClientContext.BrowserOrigin` stays
  empty). What holds: every request needs the access token, in the `Authorization` header or, for the live
  hub, in its first request; a cookie proves nothing except at the refresh of a web session (§6.3), so the cookie path
  never carries a desktop session; and no answer allows another origin to read it (WEB §7).
- The desktop client additionally proves its kind with the **workstation certificate** (issued at
  enrolment by SEC CA, M3): sign-in requests with `clientKind=desktop` from a workstation-enrolled
  client present the certificate (mTLS on a dedicated endpoint `/api/v1/auth/desktop/sign-in`), which
  sets `ClientContext.WorkstationVerified`; the session stores it (`workstation_verified`) and the
  access token carries `wkv=true`. The flag is ignored for any other client kind. Without enrolment,
  `ck=desktop` is accepted but not verified (`wkv` absent, UI warning).
- **A workstation is taken only from its certificate** (T3.16c): the session, the token (`wks`), the allowed workstations of a user, the kiosk
  exit check and the alarm audiences (ALM §13) know the id that the certificate names, and nothing else. `workstationId` in the body of any other
  sign-in has no effect. A user with allowed workstations therefore signs in from an enrolled desktop only (ids compare without case).
- **The name a client gives its workstation** (T3.16d, `workstationName` at sign-in, e.g. the computer's name) is a text of a stranger: at
  most 100 characters, no control, formatting (text direction, zero width) or separator characters, else a field error (`WorkstationNames`).
  It is kept with the session (`workstation_name`), in the token (`wkn`) and in the alarm records (ALM §8), and is always shown as **not
  verified**, also when it equals the name of an enrolled workstation. It is no identity: no rule, audience or permission reads it. A
  session with a verified workstation has none. The session answers (`GET /sessions`, `me`) carry `workstationName` and
  `workstationVerified`: the enrolled name of a verified workstation, else this one.
- Sites can require enrolled workstations for configuration sessions
  (`Identity:RequireEnrolledWorkstationForConfiguration`, default false in v1): when on, an
  administrator or a user with any `config.*` permission (`IPermissionSummaryProvider`) signing in
  without a verified desktop workstation gets `identity.signin.workstation_not_verified` (break-glass
  excepted, §11). Operators are not affected.
- `ISessionAdmission` (unchanged): hooks run in order at sign-in (also when a pending token completes
  the sign-in) and at refresh; a refusal at refresh is temporary (§6.3). The concurrent session limit
  (`SessionPolicy.MaxConcurrentSessions`) refuses the new sign-in with `identity.session.limit_reached`
  (args `max`) and never revokes an older session.

```csharp
public interface ISessionAdmission
{
    int Order { get; }
    ValueTask<Result> AdmitAsync(User user, ClientContext client, AdmissionPhase phase /* SignIn | Refresh */, CancellationToken ct);
}
```

### 12.1 Workstations (T3.16b)

The node side of the desktop workstation identity ([DSK §11.1](DSK-desktop-shell.md#111-contract-t316-shell-side-node-side-t316b),
which holds the HTTP contract). IDN owns the store and the checks; SEC signs the certificate
(`ISiteCertificateService.IssueFromCsrAsync`); the API hosts the endpoints and the mTLS listener (HST §4.1
`Http:DesktopSignIn:Port`).

```csharp
public interface IWorkstationService
{
    Task<Result<EnrolmentCode>> CreateEnrolmentCodeAsync(string? name, int validMinutes, UserId actor, CancellationToken ct);
    Task<Result<EnrolledWorkstation>> EnrollAsync(WorkstationEnrolment request, CancellationToken ct);   // anonymous caller
    Task<IReadOnlyList<Workstation>> ListAsync(CancellationToken ct);
    Task<Result> RevokeAsync(Guid id, UserId actor, CancellationToken ct);
    Task<Result<Guid>> AuthenticateAsync(X509Certificate2 certificate, string? shellVersion, CancellationToken ct); // mTLS sign-in
}
```

- **Codes.** 12 characters of the Crockford base32 alphabet (60 random bits), shown `XXXX-XXXX-XXXX`; only the
  SHA-256 of the canonical form is stored (like refresh tokens). A code is consumed atomically (`used_at` set where it is
  still null), so two enrolments racing for one code give one workstation. The workstation's name is the code's `name`
  when the administrator gave one, else the body's machine name.
- **Enrolment.** The CSR goes to SEC (proof of possession, ECDSA P-256 only); the certificate is `CN=<workstation id>`
  (a new uuid per enrolment: re-enrolling a machine makes a new workstation), client usage, 2 years. Its serial number
  and validity are kept on the workstation. `enrolledBy` is the code's creator.
- **Revocation list.** A workstation's certificate is accepted only while the workstation is not revoked
  (`revoked_at` null) and the certificate's serial number is the one recorded at enrolment: revoking a workstation
  puts its certificate on the list, and nothing else can present it. Revoking also revokes the sessions that carry the
  workstation id (`ISessionRegistry.RevokeWhereAsync`, reason `workstation revoked`).
- **Certificate check** (`AuthenticateAsync`): chain to the site CA alone (custom root trust, no online revocation),
  within validity, client-authentication usage, subject `CN=<uuid>` of a known workstation, serial and revocation as
  above. Every refusal is the same `identity.signin.workstation_certificate_invalid` (the reason is logged, 2771).
  On success `last_seen_at` and `shell_version` are updated.
- **Kiosk exit check** (`IAuthenticationService.CheckKioskExitAsync(login, password, client)`): the sign-in rate limit
  and lockout apply (a wrong password counts as a failure); `Ok` only for an enabled, valid **local** administrator
  account with the right password (directory and OIDC accounts are refused: a kiosk site keeps a local administrator).
  Every refusal is `identity.kiosk.exit_refused` (Forbidden), whatever the reason. Audited `identity.kioskExitChecked`
  (success and failure). No session, no MFA.
- **Audit**: `identity.workstationCodeCreated`, `identity.workstationEnrolled` (actor = the code's creator),
  `identity.workstationRevoked` (sensitive), `identity.kioskExitChecked`. Never a code, a key or a password.

## 13. Errors

| Code | Kind | Notes |
|---|---|---|
| `identity.signin.invalid_credentials` | Unauthenticated | Generic, no hint |
| `identity.signin.locked` | Unauthenticated | args `until` (only with correct password) |
| `identity.signin.disabled` / `expired` / `client_not_allowed` / `workstation_not_allowed` | Forbidden | |
| `identity.signin.mfa_invalid` | Unauthenticated | Wrong or expired mfaToken, wrong factor, other client; no detail |
| `identity.signin.reason_required` | Validation | Break-glass without reason (field `/reason`, §11) |
| `identity.signin.workstation_not_verified` | Forbidden | §12 |
| `identity.session.limit_reached` | TooManyRequests | args `max` |
| `identity.session.not_found` / `forbidden` | NotFound / Forbidden | Session management |
| `identity.mfa.not_enrolled` / `already_enrolled` / `vault_unavailable` | Unprocessable / Conflict / Unavailable | |
| `identity.mfa.code_invalid` | Validation | Enrolment confirmation (field `/code`) |
| `identity.webauthn.not_configured` / `invalid` | Unprocessable / Unauthenticated | `invalid` carries no detail |
| `identity.breakglass.exists` / `invalid` | Conflict / Validation | §11 |
| `identity.settings.invalid` / `unknown_key` | Validation | Start-up only (§7.1) |
| `identity.token.invalid` / `expired` / `revoked` | Unauthenticated | No detail; `invalid` also for a bad or used change token |
| `identity.refresh.invalid` / `reused` | Unauthenticated | `reused` revokes the session |
| `identity.refresh.superseded` | Conflict | Another request of the same client, on the web another tab, renewed the session a moment ago; nothing is revoked, the client comes again (§6.3) |
| `identity.client_kind.disabled` | Forbidden | `Web:Enabled` is off (WEB §7) |
| `identity.web.network_not_allowed` | Forbidden | Not from this network (`Web:AllowedNetworks`); the session stays |
| `identity.web.sso_only` | Forbidden | The web client has no password sign-in here (`Web:SsoOnly`) |
| `identity.csrf.invalid` | Forbidden | Web client only: the refresh does not prove that it comes from the page itself (§6.3) |
| `identity.sessions.unconfirmed` | Unavailable | This node could not read the revoked sessions for 60 s (§6.2); only the operation side can be read |
| `identity.user.not_found` | NotFound | |
| `identity.user.login_taken` | Validation | |
| `identity.user.login_invalid` | Validation | U1: login not 2–64 characters of `[A-Za-z0-9._@-]` (field `/login`) |
| `identity.user.last_administrator` | Conflict | |
| `identity.user.no_password` | Unprocessable | Warning of a publish (§4.1): args `login` |
| `identity.provider.users_affected` | Unprocessable | Warning of a publish that disables or deletes a provider (§4.1): args `count` |
| `identity.user.self_change_forbidden` | Forbidden | U4 |
| `identity.user.admin_required` | Forbidden | U5 |
| `identity.user.script_administrator` | Validation | U11 |
| `identity.password.too_short` / `too_long` / `invalid_characters` / `too_simple` / `contains_login` / `breached` / `reused` / `incorrect` | Validation | field errors |
| `identity.directory.unavailable` | Unavailable | No LDAP server of the provider answered (§8) |
| `identity.oidc.state_invalid` / `token_invalid` / `provider_error` | Unauthenticated | No detail (§9) |
| `identity.external.account_conflict` | Conflict | Login of a local or other-provider account (§8 step 3) |
| `identity.user.external_account` | Unprocessable | Password operation on a directory/OIDC account |
| `identity.provider.not_found` | NotFound | Unknown, or disabled at sign-in |
| `identity.provider.secret_unavailable` | Unavailable | Vault unavailable for the provider secret |
| `identity.provider.mapping_empty` / `template_invalid` / `insecure_transport` / `certificate_invalid` | Validation | Field errors of the provider (with the common field codes) |
| `identity.stepup.required` / `invalid` | Forbidden | CMD critical commands; `invalid` counts for the lockout |
| `identity.signin.workstation_certificate_invalid` | Unauthenticated | Desktop mTLS sign-in refused (§12.1); no detail |
| `identity.kiosk.exit_refused` | Forbidden | Kiosk exit check refused (§12.1); no detail |
| `workstation.enrol.invalid_code` / `invalid_csr` | Validation | Enrolment (§12.1): unknown, used or expired code (one code for all three); unreadable CSR, bad self-signature or not ECDSA P-256 |
| `workstation.not_found` | NotFound | Revoke of an unknown workstation |

## 14. Observability and security

| EventId | Level | Message |
|---|---|---|
| 2701 | Critical | No administrator account exists; run `wpctl reset-admin` |
| 2702 | Error | Bootstrap administrator could not be created: {Code} |
| 2710 | Information | User {UserId} signed in ({ClientKind}) session {SessionId} |
| 2711 | Warning | Sign-in failed for login {LoginHash} from {RemoteIp}: {Code} (login hashed in logs) |
| 2712 | Warning | Account {UserId} locked until {Until} |
| 2713 | Warning | Refresh token reuse detected; session {SessionId} revoked |
| 2720 | Information | Session {SessionId} revoked: {Reason} |
| 2730 | Warning | Break-glass sign-in by {RemoteIp}: {Reason} |
| 2731 | Warning | Break-glass account {Action} ({UserId}) by {Actor} |
| 2740 | Information | User {UserId} enrolled MFA method {Method} |
| 2741 | Warning | MFA of user {UserId} reset by {Actor} |
| 2742 | Warning | MFA verification failed for user {UserId} ({Method}) |
| 2743 | Warning | MFA token of user {UserId} invalidated after too many wrong codes |
| 2750 | Warning | User cache refresh failed; trying again (§4) |
| 2751 | Warning | Sessions could not be read; trying again (§6.2, §6.3; once per outage) |
| 2752 | Error | Revocations of the other nodes not read for {Seconds} s: only the operation side can be read (§6.2) |
| 2753 | Information | Sessions read again; changes accepted again (§6.2) |
| 2760 | Information | External account of provider {ProviderId} {Action} as user {UserId} (created / linked) |
| 2761 | Warning | Directory server {Server} of provider {ProviderId} failed: {Reason} |
| 2762 | Warning | Group mappings of provider {ProviderId} not applied to user {UserId}: {Code} |
| 2763 | Error | Directory provider {ProviderId}: {Operation} refused with LDAP result {ResultCode} (e.g. the service bind) |
| 2764 | Warning | External account of provider {ProviderId} conflicts with user {UserId}; sign-in refused |
| 2765 | Warning | OIDC sign-in with provider {ProviderId} failed: {Code} ({Reason}) |
| 2770 | Information | Workstation {WorkstationId} enrolled ({Name}) with a code of user {UserId} |
| 2771 | Warning | Workstation certificate refused ({Subject}, serial {Serial}): {Reason} |
| 2772 | Warning | Workstation {WorkstationId} revoked by {Actor} ({Sessions} sessions revoked) |
| 2790 / 2791 / 2792 | Information / Warning / Critical | Audit {Action} {Outcome} actor {Actor} subject {Subject} (normal / sensitive / critical records, until AUD takes over) |

Metrics: `watchpoint.identity.signins` (counter by `outcome`, `clientKind`, `source`),
`watchpoint.identity.sessions.active` (gauge by `clientKind`), `watchpoint.identity.hash.wait`
(histogram ms).

Security: constant-time comparisons (passwords, TOTP codes, recovery codes); no user enumeration;
tokens, secrets, codes and passwords never logged nor audited (audit details hold ids and kinds);
logins hashed in warning logs; passwords limited to 256 chars before hashing; change, MFA,
enrolment and refresh tokens and step-up proofs from the CSPRNG and stored hashed; TOTP secrets in
the vault; JWT algorithm pinned; LDAP filter escaping (RFC 4515) and DN escaping (RFC 4514).

Audit records (`IIdentityAuditSink`): `identity.signedIn`, `signInFailed` (known users only), `signedOut`, `tokenTheftDetected`,
`accountLocked`, `accountUnlocked`, `mfaEnrolled`, `mfaVerifyFailed`, `mfaReset`,
`recoveryCodesRegenerated`, `stepUp`, `unlock`, `sessionRevoked`, `refreshRepeated`, `breakGlassUsed`, `breakGlassAccountChanged`,
`providerChanged` (Sensitive; `action` created / updated / deleted), `providerTested` (Sensitive; the servers, never the login). Sign-ins record `method` (e.g. `directory`,
`oidc`, `mfa:totp`).
Passwords: `passwordChanged` (one's own; `forced` when it had to be changed) and `passwordReset` (somebody else's, Sensitive; `mustChange`). For the break-glass account only
`breakGlassAccountChanged`. `userCreated` and `userDeleted` (Sensitive) and `userUpdated` are written by `UserDirectory` for a direct change, a group action, a directory sign-in and a rights copy
(`origin`), and by a publication (§4.1). `userUpdated` has the names of the `fields` that changed, and values only of `enabled`, `administrator`, `kind` and `authSource` (then it is Sensitive):
the other values are personal. Without a change there is no entry.
System events (`ISystemEventSink`): `identity.accountLocked`, `identity.breakGlassUsed`.

## 15. Tests

Unit: `tests/service/Watchpoint.Identity.Tests`. Integration: `Watchpoint.IntegrationTests/Identity`
(PostgreSQL; LDAP tests against an OpenLDAP container `osixia/openldap` — `bitnami/openldap` is no longer published;
OIDC tests against a Keycloak container). Unit tests use an in-process LDAP server (LDAPS and StartTLS with a test CA)
and a fake OpenID provider; the integration fixtures are `OpenLdapContainer` (CA and server certificate made per run) and
`KeycloakContainer` (realm import, plays the browser on the login page) in `Watchpoint.Testing.Containers`.

| Id | Layer | Test |
|---|---|---|
| IDN-U-001 | U | Login rules U1 (pattern, length, case-insensitive uniqueness) |
| IDN-U-002 | U | Template/script users cannot sign in (generic error) |
| IDN-U-003 | U | Last administrator protected (delete, disable, demote, expire) |
| IDN-U-004 | U | Self-change of admin/enabled/kind forbidden |
| IDN-U-005 | U | Only administrators create administrators |
| IDN-U-006 | U | Effective status computation (disabled, expired before/after window, locked) |
| IDN-U-007 | U | Soft delete keeps record; login reusable after 30 days |
| IDN-U-008 | U | Argon2id hash format and verification; wrong password fails |
| IDN-U-009 | U | Rehash on parameter upgrade |
| IDN-U-010 | U | Hash pool bound: 10 concurrent sign-ins → max 4 hashing; waits beyond 5 s → rate limited |
| IDN-U-011 | U | Unknown login takes dummy-hash path (timing within ±20 % of known user) |
| IDN-U-012 | U | Password policy: each rule with valid/invalid examples incl. passphrase ≥ 16 |
| IDN-U-013 | U | Breached list match case-insensitive |
| IDN-U-014 | U | Password history rejects last 5 |
| IDN-U-015 | U | Sign-in success creates session and tokens, updates LastSignInAt |
| IDN-U-016 | U | Rate limit per IP and per login |
| IDN-U-017 | U | Wrong password increments failures; 5th locks for 15 min |
| IDN-U-018 | U | During lockout: wrong password → invalid_credentials; correct → locked with `until` |
| IDN-U-019 | U | Progressive lockout doubling to 24 h |
| IDN-U-020 | U | Disabled / expired / client not allowed / workstation not allowed errors |
| IDN-U-021 | U | Admission hooks called in order; first failure returned |
| IDN-U-022 | U | MustChangePassword → change token flow; change completes sign-in |
| IDN-U-023 | U | Access token claims and lifetime; signature ES256 with kid |
| IDN-U-024 | U | Token validation: wrong aud/iss/expired/not-before/bad signature rejected; 30 s skew accepted |
| IDN-U-025 | U | Revoked session rejected immediately via revocation set |
| IDN-U-026 | U | Signing key rotation: new key signs, old key validates for 1 day, then rejected |
| IDN-U-027 | U | Refresh rotation returns new token; old token invalid |
| IDN-U-028 | U | Refresh reuse, after the successor was used, revokes the whole session |
| IDN-U-029 | U | Refresh binding to client instance and kind |
| IDN-U-030 | U | Sliding idle and absolute session lifetimes |
| IDN-I-001 | I | Users persisted; unique login_norm enforced by DB |
| IDN-I-002 | I | Sign-in → refresh → sign-out through API host; cookie for web, body for desktop |
| IDN-I-003 | I | Two nodes on PostgreSQL (migration `SessionChanges`): a session revoked on one is refused on the other after its next read; `changed_at` by the clock of the database, `side` stored |
| IDN-I-004 | I | Bootstrap admin from environment variable; MustChangePassword in Production |
| IDN-I-005 | I | No administrator and no variable → log 2701 |
| IDN-I-006 | I | Password change revokes other sessions |
| IDN-U-101 | U | Password NFKC normalisation (composed/decomposed, ligature); invalid Unicode refused without exception |
| IDN-U-102 | U | Password > 256 chars → `too_long`, never hashed; sign-in with impossible input takes the dummy-hash path for known and unknown logins alike, no lockout failure |
| IDN-U-103 | U | Busy hash pool → `common.rate_limited` on sign-in, create, reset and change (no exception) |
| IDN-U-104 | U | Stored hash with out-of-range parameters or truncated hash never verifies; salts differ per hash |
| IDN-U-105 | U | Token algorithm pinned: `none`, HS256 with the public key, foreign key, missing `kid`, ES384, missing `exp`, tampered payload refused without detail |
| IDN-U-106 | U | Signing keys stored in bootstrap secrets and loaded by another ring (restart, other node); unknown `kid` reloads; store failure fails closed |
| IDN-U-107 | U | Explicit rotation: new key signs at once, previous key validates 1 day then is refused |
| IDN-U-108 | U | Concurrent refresh with one token: exactly one rotation, the others `superseded`, the session goes on; `rotated_at` concurrency token; token stored hashed |
| IDN-U-109 | U | Revocation set and active sessions loaded from the database after a restart; `RevokeWhereAsync` reaches earlier sessions |
| IDN-U-110 | U | Revocation not lost under concurrent `Touch`; concurrent/double revoke published once, first reason kept |
| IDN-U-111 | U | Change token: random 32 bytes, one live token per user, single use, kept on refused password, expiry, refused when the account was disabled meanwhile |
| IDN-U-112 | U | Own password change revokes the other sessions (all without current session); wrong current password counts for the lockout |
| IDN-U-113 | U | Only administrators promote to administrator (U5 on update) |
| IDN-U-114 | U | Rate limiter memory bounded: overlong logins share a bucket, stale keys dropped |
| IDN-U-115 | U | Concurrent failures all counted (5 at once lock); lock count decays after 24 h |
| IDN-U-116 | U | Bootstrap admin: failure logged 2702 + 2701 without the password; created once, later starts change nothing |
| IDN-U-117 | U | Access token `exp` ≤ session end; unknown or missing `ck` refused |
| IDN-U-118 | U | Active login stays unique when an older deleted user had the same login |
| IDN-U-119 | U | Refresh for a disabled, deleted or expired user is refused and revokes the session; nothing rotated |
| IDN-U-120 | U | Refresh refused by an admission hook leaves the token usable; it refreshes once the hook allows, and after the new token was used the old one is a reuse |
| IDN-U-121 | U | Concurrent refresh with checks: one winner, checks run once; a reused token never reaches the checks |
| IDN-U-122 | U | `password_history` keeps the last 5 hashes only (reset and own change); policy unchanged |
| IDN-U-123 | U | Sign-in succeeds when the user row is changed during it (`LastSignInAt` write is best effort) |
| IDN-U-124 | U | Kind changed to Template or Script revokes the sessions; another kind keeps them |
| IDN-U-125 | U | Settings: the defaults of §7.1 apply when no `Identity:*` key is set; the issuer carries the site id |
| IDN-U-126 | U | Settings: every key of §7.1 is bound (ISO 8601 durations, lists) |
| IDN-U-127 | U | Settings: invalid, out-of-range, unknown keys and WebAuthn origin rules are all reported with their key and code; nothing applied |
| IDN-U-128 | U | Issuer per site: a token of site A is refused by site B with the same keys, without detail |
| IDN-U-129 | U | Bound settings reach the services (lockout threshold and duration, token lifetime) |
| IDN-U-031 | U | LDAP filter and DN escaping (RFC 4515/4514) with injection attempts |
| IDN-U-032 | U | LDAP: user search then user bind; wrong password → invalid_credentials |
| IDN-U-033 | U | LDAP: JIT provisioning creates user with Directory source and attributes |
| IDN-U-034 | U | LDAP: existingOnly refuses unknown users |
| IDN-U-035 | U | LDAP: group mapping applies first matching template and user groups (RGT fake) |
| IDN-U-036 | U | LDAP: nested group resolution query uses matching rule in chain |
| IDN-U-037 | U | LDAP: server failover to second server |
| IDN-U-038 | U | LDAP: unreachable → directory.unavailable |
| IDN-U-039 | U | LDAP: insecure transport refused unless allowed |
| IDN-U-040 | U | Directory users have no local password; local password endpoints refuse |
| IDN-U-041 | U | OIDC start: state, nonce, PKCE S256 generated; redirect URL correct |
| IDN-U-042 | U | OIDC callback: state single use, expiry |
| IDN-U-043 | U | OIDC ID token validation: signature, iss, aud, nonce, exp |
| IDN-U-044 | U | OIDC claim mapping configurable (preferred_username vs email) |
| IDN-U-045 | U | OIDC groups claim → mappings |
| IDN-U-046 | U | OIDC exchange code single use, 60 s |
| IDN-U-047 | U | Desktop loopback redirect allowed only for 127.0.0.1 with any port |
| IDN-U-048 | U | Mobile custom scheme redirect allowed only for `watchpoint://auth/callback` |
| IDN-U-049 | U | Provider secrets read from vault |
| IDN-U-050 | U | Provider misconfiguration reported as validation errors |
| IDN-I-007 | I | LDAP end-to-end with OpenLDAP container (bind, groups, JIT) |
| IDN-I-008 | I | LDAPS with custom CA pin |
| IDN-I-009 | I | OIDC end-to-end with Keycloak container (code + PKCE) |
| IDN-I-010 | I | OIDC with groups claim and mapping |
| IDN-I-011 | I | Directory change of display name synced at next sign-in |
| IDN-I-012 | I | Directory down while break-glass works |
| IDN-I-013 | I | Edits in place are stored on PostgreSQL (contexts do not track by default): fifth failure locks, a rotated refresh token is detected on reuse, session revocation, password reset and soft delete are in the tables (T0.21) |
| IDN-I-014 | I | Workstations on PostgreSQL (migration `Workstations`): code, enrolment, list, certificate check, revoke |
| IDN-U-051 | U | MFA policy resolution (user overrides, site policy, configuration users) |
| IDN-U-052 | U | TOTP enrolment URI format and confirm |
| IDN-U-053 | U | TOTP window ±1 step; replay of same step rejected |
| IDN-U-054 | U | TOTP secret stored in vault, not in DB |
| IDN-U-055 | U | Recovery codes single use, hashed |
| IDN-U-056 | U | WebAuthn registration and assertion with a software authenticator: wrong origin, RP id, challenge, user, expired or reused challenge, unknown key refused |
| IDN-U-057 | U | WebAuthn sign counter regression rejected |
| IDN-U-058 | U | MFA verify with mfaToken single use, 5 min |
| IDN-U-059 | U | 5 wrong MFA codes invalidate mfaToken and count as failures |
| IDN-U-060 | U | Step-up token bound to session, 5 min |
| IDN-U-061 | U | Admin MFA reset audited |
| IDN-U-062 | U | Break-glass: local only, reason required, desktop only, 2 h sessions |
| IDN-U-063 | U | Break-glass produces critical audit and system event |
| IDN-U-064 | U | Break-glass bypasses MFA but not rate limits |
| IDN-U-065 | U | Client kind claim set from request; web cannot claim desktop through web origin (cookie path) |
| IDN-U-066 | U | Desktop mTLS sign-in endpoint sets `wksVerified=true` |
| IDN-U-067 | U | Require enrolled workstation for configuration sessions when enabled |
| IDN-U-068 | U | Concurrent session limit enforced at sign-in (oldest not revoked; new refused) |
| IDN-U-069 | U | Session list and revoke by administrator |
| IDN-U-070 | U | Revoke where predicate (used by MNT) |
| IDN-U-071 | U | User disabled → sessions revoked |
| IDN-U-072 | U | Administrator flag removed → sessions revoked |
| IDN-U-073 | U | Account locked system event published |
| IDN-U-074 | U | Logins hashed in warning logs; tokens/passwords never logged (`SecretLeakDetector`) |
| IDN-U-075 | U | Password length > 256 rejected before hashing |
| IDN-U-076 | U | Sign-in admission by MNT returns maintenance error |
| IDN-U-077 | U | Expired user mid-session → refresh refused |
| IDN-U-078 | U | Language of user returned in token and `me` |
| IDN-U-079 | U | `me` returns effective permissions summary from RGT |
| IDN-U-080 | U | Unlock by administrator clears lockout |
| IDN-U-130 | U | TOTP matches the RFC 6238 test vectors (8 and 6 digits); base32 of RFC 4648 |
| IDN-U-131 | U | Partial sign-in cannot refresh or skip the second factor: mfaToken refused by refresh, token validation, change flow; forced password change still owes MFA; user disabled meanwhile refused at the factor |
| IDN-U-132 | U | MFA required without enrolment: enrolment token bound to the client, allows the enrolment only, wrong code counted, completion signs in with recovery codes, 10 min expiry |
| IDN-U-133 | U | Concurrent verifications of one TOTP or recovery code accept it once |
| IDN-U-134 | U | Break-glass account: reserved login and kind, local only, single, administrator forced, no silent change (kind, admin, source, MFA refused; enable and password reset audited Critical, log 2731) |
| IDN-U-135 | U | Synchronous reads never open a connection synchronously (#272): with synchronous opens refused, `Get`, `FindByLogin` (trimmed, case-insensitive), `Query` (text, enabled, limit) and `IsRevoked` work once the user cache and the session registry are loaded asynchronously; create, update and delete keep the cache current at once |
| IDN-U-136 | U | The user cache follows another node's writes: a missed read asks for one refresh; the refresh brings the created, disabled and deleted users and raises `Changed` (Created, Updated, Deleted) once each, nothing when unchanged; a local write is announced once |
| IDN-U-137 | U | Workstation enrolment codes: 12 Crockford base32 characters shown `XXXX-XXXX-XXXX`, only the SHA-256 stored, validity 5…1440 min (default 60), name ≤ 100, audited (§12.1) |
| IDN-U-138 | U | Enrolment: certificate `CN=<id>`, client usage, 2 years, chains to the site CA, serial kept; code consumed; sign-in rate limit per address; unknown, used and expired codes give the same `workstation.enrol.invalid_code`; unreadable CSR, bad self-signature or RSA key → `invalid_csr`; name from the code else the body; `enrolledBy` = code creator; audited |
| IDN-U-139 | U | Two concurrent enrolments with one code → one workstation, the other `invalid_code` |
| IDN-U-140 | U | Certificate check: enrolled certificate accepted (last seen and shell version updated); another CA, expired, unknown workstation, other serial for the same id, revoked, no client usage → the same `workstation_certificate_invalid` |
| IDN-U-141 | U | Revoke: listed with `revokedAt`, certificate refused from then on, sessions carrying the workstation revoked, audited (sensitive); unknown id → `workstation.not_found` |
| IDN-U-142 | U | Kiosk exit check: valid local administrator → ok; wrong password, unknown login, non-administrator, disabled, directory account → the same `identity.kiosk.exit_refused`; a wrong password counts for the lockout and a locked account is refused; rate-limited; audited success and failure |
| IDN-U-143 | U | User update clear flags: `UserClearFields` empties email, phone, time zone and validity bounds while `null` fields keep their value; clearing `validUntil` on the only administrator succeeds, a past `validUntil` gives `identity.user.last_administrator` |
| IDN-U-144 | U | U8: a non-administrator with `config.users.edit` is refused (`identity.user.admin_required`, version unchanged, `Denied` audit) setting the password of, changing (one case per field group: identity, status, validity, authentication, MFA, access) and deleting an administrator and a break-glass account; a disabled administrator is no administrator; the same changes on a normal user work, an administrator and the system manage administrators |
| IDN-U-145 | U | U9: a non-administrator setting a normal user's password, or changing another user's `authSource`, `externalId` or `externalProvider`, is refused (`identity.user.admin_required`, `Denied` audit); giving the same values again works; an administrator and the system set them; creating a user with a password stays allowed |
| IDN-U-146 | U | A password sign-in updates the cached user | After the sign-in the cache has `LastSignInAt` and the new version; an update with that version succeeds (T1.10c) |
| IDN-U-147 | U | A sign-in never puts an older user over a newer one | User disabled, or deleted, between the sign-in's save and its update of the cache → stays so, also after a refresh (T1.10c) |
| IDN-U-148 | U | A refresh and a late write keep the higher version | Older write during a refresh that reads a newer row → the row wins; older write after a refresh saw the deletion → the user stays deleted (T1.10c) |
| IDN-U-149 | U | Published accounts (§4.1): created without a password (warning), restored without password and sessions; the version ignores sign-ins and password changes |
| IDN-U-150 | U | The last administrator is judged on all changes together, and one must be able to sign in |
| IDN-U-151 | U | The publisher is held to U4, U5, U8 and U9; restoring an account needs an administrator; refusals audited `Denied`; the break-glass account is not published |
| IDN-U-152 | U | Values, logins and versions of published accounts |
| IDN-U-153 | U | Sessions end after the commit, direct changes wait for a publish, a rollback leaves nothing |
| IDN-U-154 | U | Provider secrets: kept, exchanged at the commit, removed; never in an audit record; disabling the provider of the last administrator refused |
| IDN-U-155 | U | A session of another node is read without a synchronous open (no free pooled connection): `/auth/me` answers; the next read comes from memory (T1.10d) |
| IDN-U-156 | U | The same for step-up, passkey step-up, session revocation and refresh (T1.10d) |
| IDN-U-157 | U | A revoked, expired or unknown session of another node is refused (T1.10d) |
| IDN-U-158 | U | A failed read lets nobody in and is not remembered (T1.10d) |
| IDN-U-180 | U | U3 for providers: disabling or deleting the one the last administrator signs in through is refused, nothing changes, the secret stays; allowed with another administrator who can sign in, and for changes that keep it enabled |
| IDN-U-181 | U | U3 for direct changes of users: only administrators who can sign in count (password, enabled provider, valid today); the last one is not moved to a source it cannot sign in with; a site that has none already can be repaired |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.18 | §4–§7, §13, §14 (part 1) | IDN-U-001…IDN-U-030, IDN-I-001…IDN-I-006 |
| T1.18r | §4–§7, §13, §14 (security review and fixes of T1.18) | IDN-U-101…IDN-U-124 (+ IDN-U-001…030, IDN-I-001…006 still passing) |
| T1.18s | §6.2 issuer, §7.1 settings binding | IDN-U-125…IDN-U-129, HST-U-046, HST-U-047 |
| T3.07 | §8, §9 | IDN-U-031…IDN-U-050, IDN-I-007…IDN-I-012 |
| T3.08 | §10–§12 (+ §6.1 step 8, §6.4 manager, §7.2 part 2 endpoints) | IDN-U-051…IDN-U-080, IDN-U-130…IDN-U-134 |
| T1.18t | §4 user cache, §6.3 session registry load, §14 (#272) | IDN-U-135, IDN-U-136 |
| T0.21 | §4–§7 (persistence of edits; contexts do not track, STO §5) | IDN-I-013, IDN-U-009 and IDN-U-017 (stored rehash, failure reset); Identity unit harness does not track (ARCH-12) |
| T3.16b | §12.1 (node side of DSK §11.1) | IDN-U-137…IDN-U-142, IDN-I-014 |
| T3.14 | §3 U8–U9, §7.2 user administration and session endpoints used by the configuration UI | IDN-U-143…IDN-U-145 |
| T1.10d | §6.3 (a session of another node) | IDN-U-155…IDN-U-158 |
| T1.10c | §4, §6.3 (loaded at start-up, refused before) | IDN-U-109, IDN-U-135 (extended), IDN-U-146…IDN-U-148 |
| T3.02e | §4.1 | IDN-U-149…IDN-U-154, CFG-I-014, CFG-I-015 |
| T3.02g | §4 U3 | IDN-U-180, IDN-U-181 |
