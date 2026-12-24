using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Workstations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Identity.Tests;

/// <summary>Desktop workstations: codes, enrolment, certificate check, revocation, kiosk exit check (spec IDN §12.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed partial class WorkstationTests : IAsyncLifetime
{
    private const string Password = "ValidPassword123!";
    private static readonly ChangeContext _systemCtx = new(null, "test");
    private static readonly ClientContext _kiosk = new(ClientKind.Desktop, "inst-1", RemoteIp: IPAddress.Parse("10.1.2.3"));

    private readonly string _data = Directory.CreateTempSubdirectory("wp-wks-").FullName;
    private readonly RaceInterceptor _race = new();
    private readonly TestIdentityHarness _harness;
    private readonly ServiceProvider _secrets;
    private readonly WorkstationService _service;
    private UserId _admin;

    public WorkstationTests()
    {
        _harness = new TestIdentityHarness(interceptor: _race);
        _secrets = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(_harness.Clock)
            .AddWatchpointSecrets(new ConfigurationBuilder().Build(), o =>
            {
                o.DataDirectory = _data;
                o.NodeId = "node-1";
                o.SiteName = "Workstation site";
                o.MasterKeyProvider = "file";
            })
            .BuildServiceProvider();
        _service = new WorkstationService(_harness.DbFactory, Certificates, _harness.SessionRegistry, _harness.Auditor,
            new Internal.Lockout.SignInRateLimiter(_harness.Clock, new SignInRateLimiterOptions(RatePerIp: 1000)), _harness.Clock);
    }

    public async ValueTask InitializeAsync() =>
        _admin = (await _harness.UserDirectory.CreateAsync(new NewUser("wks.admin", "Admin", Administrator: true, Mfa: MfaPolicy.NotRequired), Password, _systemCtx, Ct)).Value;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ISiteCertificateService Certificates => _secrets.GetRequiredService<ISiteCertificateService>();

    public async ValueTask DisposeAsync()
    {
        await _secrets.DisposeAsync();
        _harness.Dispose();
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task IDN_U_137_Enrolment_codes_are_random_hashed_bounded_and_audited()
    {
        var code = (await _service.CreateEnrolmentCodeAsync("  Control room 1  ", 60, _admin, Ct)).Value;
        CodePattern().IsMatch(code.Code).ShouldBeTrue(code.Code);
        code.ExpiresAt.ShouldBe(_harness.Clock.GetUtcNow().AddMinutes(60));
        (await _service.CreateEnrolmentCodeAsync(null, 5, _admin, Ct)).Value.Code.ShouldNotBe(code.Code);

        // Only the hash of the canonical code is stored.
        await using (var db = await _harness.DbFactory.CreateDbContextAsync(Ct))
        {
            var rows = await db.WorkstationEnrolmentCodes.ToListAsync(Ct);
            rows.Count.ShouldBe(2);
            var row = rows.Single(r => r.Name == "Control room 1");
            row.CodeHash.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(code.Code.Replace("-", "", StringComparison.Ordinal)))));
            rows.ShouldAllBe(r => !r.CodeHash.Contains(code.Code.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));
            row.CreatedBy.ShouldBe(_admin);
        }

        // Bounds.
        Fields(await _service.CreateEnrolmentCodeAsync(null, 4, _admin, Ct)).ShouldBe(["/validMinutes"]);
        Fields(await _service.CreateEnrolmentCodeAsync(null, 1441, _admin, Ct)).ShouldBe(["/validMinutes"]);
        Fields(await _service.CreateEnrolmentCodeAsync(new string('n', 101), 60, _admin, Ct)).ShouldBe(["/name"]);
        (await _service.CreateEnrolmentCodeAsync(null, 1440, _admin, Ct)).IsSuccess.ShouldBeTrue();

        // Audited, never with the code.
        var audited = _harness.Audit.Of("identity.workstationCodeCreated").ToList();
        audited.Count.ShouldBe(3);
        audited[0].Actor.ShouldBe(_admin);
        audited.ShouldAllBe(r => r.Details.Values.All(v => v == null || !v.Contains(code.Code, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task IDN_U_138_Enrolment_issues_the_certificate_and_consumes_the_code()
    {
        var code = (await _service.CreateEnrolmentCodeAsync(null, 60, _admin, Ct)).Value;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // The code is accepted as typed: lower case, other separators, Crockford look-alikes (O → 0, I/L → 1).
        var typed = code.Code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal).Replace('0', 'o').Replace('1', 'l');
        var enrolled = (await _service.EnrollAsync(Request(typed, Csr(key), name: "PC-CTRL-01"), Ct)).Value;

        using (var certificate = X509Certificate2.CreateFromPem(enrolled.CertificatePem))
        {
            certificate.GetNameInfo(X509NameType.SimpleName, false).ShouldBe(enrolled.WorkstationId.ToString());
            certificate.Subject.ShouldBe("CN=" + enrolled.WorkstationId);
            certificate.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(key.ExportSubjectPublicKeyInfo());
            certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value).ShouldBe(["1.3.6.1.5.5.7.3.2"]);
            certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages.ShouldBe(X509KeyUsageFlags.DigitalSignature);
            certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeFalse();
            (certificate.NotAfter.ToUniversalTime() - _harness.Clock.GetUtcNow().UtcDateTime).TotalDays.ShouldBe(730, 1);
            enrolled.NotAfter.ShouldBe(new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(Certificates.GetCaCertificate());
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = _harness.Clock.GetUtcNow().UtcDateTime;
            chain.Build(certificate).ShouldBeTrue();

            var listed = (await _service.ListAsync(Ct)).ShouldHaveSingleItem();
            listed.Id.ShouldBe(enrolled.WorkstationId);
            listed.Name.ShouldBe("PC-CTRL-01");
            listed.Os.ShouldBe("win32");
            listed.OsVersion.ShouldBe("10.0.26100");
            listed.ShellVersion.ShouldBe("1.4.0");
            listed.EnrolledBy.ShouldBe(_admin);
            listed.EnrolledAt.ShouldBe(_harness.Clock.GetUtcNow());
            listed.CertificateNotAfter.ShouldBe(enrolled.NotAfter);
            listed.RevokedAt.ShouldBeNull();
            listed.LastSeenAt.ShouldBeNull();
            await using var db = await _harness.DbFactory.CreateDbContextAsync(Ct);
            (await db.Workstations.SingleAsync(Ct)).CertificateSerial.ShouldBe(certificate.SerialNumber);
        }

        // Used, unknown and expired codes: one answer.
        (await _service.EnrollAsync(Request(code.Code, Csr(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");
        (await _service.EnrollAsync(Request("ZZZZ-ZZZZ-ZZZZ", Csr(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");
        (await _service.EnrollAsync(Request("ZZZZ-ZZZZ-ZZ", Csr(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");
        var expiring = (await _service.CreateEnrolmentCodeAsync("Lobby", 5, _admin, Ct)).Value;
        _harness.Clock.Advance(TimeSpan.FromMinutes(5));
        (await _service.EnrollAsync(Request(expiring.Code, Csr(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");

        // CSRs: unreadable, tampered (bad self-signature), RSA key — checked without using the code.
        var fresh = (await _service.CreateEnrolmentCodeAsync("Lobby", 60, _admin, Ct)).Value;
        (await _service.EnrollAsync(Request(fresh.Code, "-----BEGIN CERTIFICATE REQUEST-----\nAAAA\n-----END CERTIFICATE REQUEST-----"), Ct))
            .Error.Code.Value.ShouldBe("workstation.enrol.invalid_csr");
        (await _service.EnrollAsync(Request(fresh.Code, Tampered(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_csr");
        using (var rsa = RSA.Create(2048))
        {
            var rsaCsr = new CertificateRequest("CN=PC", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
            (await _service.EnrollAsync(Request(fresh.Code, rsaCsr), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_csr");
        }

        // The code survived the refused CSRs; its name wins over the machine name.
        var second = (await _service.EnrollAsync(Request(fresh.Code, Csr(key), name: "PC-LOBBY-7"), Ct)).Value;
        (await _service.ListAsync(Ct)).Single(w => w.Id == second.WorkstationId).Name.ShouldBe("Lobby");

        // Body validation.
        var invalid = await _service.EnrollAsync(new WorkstationEnrolment(fresh.Code, Csr(key), "", "beos", new string('v', 101), "", "not-a-uuid"), Ct);
        Fields(invalid).ShouldBe(["/clientInstanceId", "/name", "/os", "/osVersion", "/shellVersion"], ignoreOrder: true);

        // Rate-limited per address like the sign-in.
        var limited = new WorkstationService(_harness.DbFactory, Certificates, _harness.SessionRegistry, _harness.Auditor,
            new Internal.Lockout.SignInRateLimiter(_harness.Clock), _harness.Clock);
        var answers = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            answers.Add((await limited.EnrollAsync(Request("ZZZZ-ZZZZ-ZZZZ", Csr(key)) with { RemoteIp = IPAddress.Parse("10.6.6.6") }, Ct)).Error.Code.Value);
        }

        answers.ShouldContain("common.rate_limited");
        answers.Take(20).ShouldAllBe(a => a == "workstation.enrol.invalid_code");
        (await limited.EnrollAsync(Request("ZZZZ-ZZZZ-ZZZZ", Csr(key)) with { RemoteIp = IPAddress.Parse("10.6.6.7") }, Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");

        // Audited with the code's creator as actor.
        var audited = _harness.Audit.Of("identity.workstationEnrolled").ToList();
        audited.Count.ShouldBe(2);
        audited.ShouldAllBe(r => r.Actor == _admin && r.Outcome == IdentityAuditOutcome.Success);
        audited[0].Details["workstationId"].ShouldBe(enrolled.WorkstationId.ToString());
    }

    [Fact]
    public async Task IDN_U_139_Two_enrolments_racing_for_one_code_make_one_workstation()
    {
        var code = (await _service.CreateEnrolmentCodeAsync(null, 60, _admin, Ct)).Value;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // The other enrolment consumes the code after this one has read it, before this one's UPDATE.
        _race.BeforeConsume = () =>
        {
            using var other = _harness.DbFactory.CreateDbContext();
            other.WorkstationEnrolmentCodes.ExecuteUpdate(u => u.SetProperty(c => c.UsedAt, _harness.Clock.GetUtcNow()));
        };
        (await _service.EnrollAsync(Request(code.Code, Csr(key)), Ct)).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");
        _race.Fired.ShouldBeTrue();
        (await _service.ListAsync(Ct)).ShouldBeEmpty();
        _harness.Audit.Of("identity.workstationEnrolled").ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_140_Certificate_check_accepts_only_the_enrolled_certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrolled = await EnrollAsync(key);
        using var certificate = X509Certificate2.CreateFromPem(enrolled.CertificatePem);

        _harness.Clock.Advance(TimeSpan.FromHours(1));
        (await _service.AuthenticateAsync(certificate, "1.5.0", Ct)).Value.ShouldBe(enrolled.WorkstationId);
        var seen = (await _service.ListAsync(Ct)).Single();
        seen.LastSeenAt.ShouldBe(_harness.Clock.GetUtcNow());
        seen.ShellVersion.ShouldBe("1.5.0");

        // Another CA, same subject.
        using (var otherCaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var caRequest = new CertificateRequest("CN=Other CA", otherCaKey, HashAlgorithmName.SHA256);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var now = _harness.Clock.GetUtcNow();
            using var otherCa = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
            var leafRequest = new CertificateRequest("CN=" + enrolled.WorkstationId, key, HashAlgorithmName.SHA256);
            leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            using var foreign = leafRequest.Create(otherCa, now.AddDays(-1), now.AddYears(1), certificate.GetSerialNumber().Reverse().ToArray());
            await RefusedAsync(foreign);
        }

        // Same id, another certificate of the site CA (not the one issued at enrolment).
        var reissued = (await Certificates.IssueFromCsrAsync(Csr(key),
            new CertificateRequestSpec(enrolled.WorkstationId.ToString(), [], [], CertificateUsage.Client, TimeSpan.FromDays(30)), Ct)).Value;
        using (reissued)
        {
            await RefusedAsync(reissued);
        }

        // A certificate of the site CA for no workstation.
        using (var stranger = (await Certificates.IssueFromCsrAsync(Csr(key),
            new CertificateRequestSpec(Guid.NewGuid().ToString(), [], [], CertificateUsage.Client, TimeSpan.FromDays(30)), Ct)).Value)
        {
            await RefusedAsync(stranger);
        }

        // Without client authentication usage, even when recorded as the workstation's certificate.
        using (var server = (await Certificates.IssueFromCsrAsync(Csr(key),
            new CertificateRequestSpec(enrolled.WorkstationId.ToString(), ["pc.example"], [], CertificateUsage.Server, TimeSpan.FromDays(30)), Ct)).Value)
        {
            await SetSerialAsync(enrolled.WorkstationId, server.SerialNumber);
            await RefusedAsync(server);
            await SetSerialAsync(enrolled.WorkstationId, certificate.SerialNumber);
        }

        // The site CA itself.
        await RefusedAsync(Certificates.GetCaCertificate());

        // Expired.
        (await _service.AuthenticateAsync(certificate, null, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Clock.Advance(TimeSpan.FromDays(731));
        await RefusedAsync(certificate);
    }

    [Fact]
    public async Task IDN_U_141_Revoke_lists_the_workstation_refuses_its_certificate_and_ends_its_sessions()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrolled = await EnrollAsync(key);
        var other = await EnrollAsync(key);
        using var certificate = X509Certificate2.CreateFromPem(enrolled.CertificatePem);
        using var otherCertificate = X509Certificate2.CreateFromPem(other.CertificatePem);
        var auth = _harness.CreateAuthService();
        var onIt = (await auth.SignInLocalAsync(new SignInRequest("wks.admin", Password,
            _kiosk with { WorkstationId = enrolled.WorkstationId.ToString(), WorkstationVerified = true }), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        var elsewhere = (await auth.SignInLocalAsync(new SignInRequest("wks.admin", Password,
            _kiosk with { WorkstationId = other.WorkstationId.ToString(), WorkstationVerified = true }), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();

        var operatorId = (await _harness.UserDirectory.CreateAsync(new NewUser("someone", "Someone"), Password, _systemCtx, Ct)).Value;
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));
        (await _service.RevokeAsync(enrolled.WorkstationId, operatorId, Ct)).IsSuccess.ShouldBeTrue();

        (await _service.ListAsync(Ct)).Single(w => w.Id == enrolled.WorkstationId).RevokedAt.ShouldBe(_harness.Clock.GetUtcNow());
        (await _service.ListAsync(Ct)).Single(w => w.Id == other.WorkstationId).RevokedAt.ShouldBeNull();
        await RefusedAsync(certificate);
        (await _service.AuthenticateAsync(otherCertificate, null, Ct)).IsSuccess.ShouldBeTrue();
        (await _harness.SessionRegistry.GetAsync(onIt.Tokens.Session, Ct)).Value.RevokedAt.ShouldNotBeNull();
        (await _harness.SessionRegistry.GetAsync(elsewhere.Tokens.Session, Ct)).Value.RevokedAt.ShouldBeNull();

        var audited = _harness.Audit.Of("identity.workstationRevoked").ShouldHaveSingleItem();
        audited.Severity.ShouldBe(IdentityAuditSeverity.Sensitive);
        audited.Actor.ShouldBe(operatorId);
        audited.Details["sessionsRevoked"].ShouldBe("1");

        // Again: nothing more happens; unknown id: not found.
        (await _service.RevokeAsync(enrolled.WorkstationId, operatorId, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Audit.Of("identity.workstationRevoked").Count().ShouldBe(1);
        (await _service.RevokeAsync(Guid.NewGuid(), operatorId, Ct)).Error.Code.Value.ShouldBe("workstation.not_found");
    }

    [Fact]
    public async Task IDN_U_142_Kiosk_exit_check_passes_only_a_local_administrator()
    {
        var auth = _harness.CreateAuthService();
        (await auth.CheckKioskExitAsync("wks.admin", Password, _kiosk, Ct)).IsSuccess.ShouldBeTrue();
        _harness.SessionRegistry.ListActive(new SessionQuery()).ShouldBeEmpty();

        var operatorId = (await _harness.UserDirectory.CreateAsync(new NewUser("op.one", "Operator"), Password, _systemCtx, Ct)).Value;
        (await _harness.UserDirectory.CreateAsync(new NewUser("old.admin", "Old", Enabled: false, Administrator: true, Mfa: MfaPolicy.NotRequired), Password, _systemCtx, Ct))
            .IsSuccess.ShouldBeTrue();
        await _harness.UserDirectory.CreateAsync(new NewUser("ldap.admin", "Directory", Administrator: true, AuthSource: AuthSource.Directory, ExternalId: "cn=a"), null, _systemCtx, Ct);

        foreach (var (login, password) in new[] { ("wks.admin", "WrongPassword123!"), ("nobody", Password), ("op.one", Password), ("old.admin", Password), ("ldap.admin", Password) })
        {
            (await auth.CheckKioskExitAsync(login, password, _kiosk with { RemoteIp = IPAddress.Parse("10.9.9." + login.Length) }, Ct))
                .Error.Code.Value.ShouldBe("identity.kiosk.exit_refused", login);
        }

        var outcomes = _harness.Audit.Of("identity.kioskExitChecked").ToList();
        outcomes.Count.ShouldBe(6);
        outcomes[0].Outcome.ShouldBe(IdentityAuditOutcome.Success);
        outcomes[0].Actor.ShouldBe(_admin);
        outcomes.Skip(1).ShouldAllBe(r => r.Outcome == IdentityAuditOutcome.Failure);
        outcomes[3].Subject.ShouldBe(operatorId);

        // A wrong password counts for the lockout; once locked, even the right one is refused.
        for (var i = 0; i < 6; i++)
        {
            await auth.CheckKioskExitAsync("wks.admin", "WrongPassword123!", _kiosk with { RemoteIp = IPAddress.Parse("10.8.0." + i) }, Ct);
        }

        (await _harness.LockoutService.CheckLockoutAsync(_admin, Ct)).Item1.ShouldBeTrue();
        (await auth.CheckKioskExitAsync("wks.admin", Password, _kiosk with { RemoteIp = IPAddress.Parse("10.8.1.1") }, Ct)).Error.Code.Value.ShouldBe("identity.kiosk.exit_refused");

        // Rate-limited like the sign-in.
        var limited = _harness.CreateAuthService(new Internal.Lockout.SignInRateLimiter(_harness.Clock));
        var answers = new List<string?>();
        for (var i = 0; i < 30; i++)
        {
            var result = await limited.CheckKioskExitAsync("op.one", Password, _kiosk with { RemoteIp = IPAddress.Parse("10.7.7.7") }, Ct);
            answers.Add(result.IsSuccess ? null : result.Error.Code.Value);
        }

        answers.ShouldAllBe(a => a == "identity.kiosk.exit_refused");
        _harness.Audit.Of("identity.kioskExitChecked").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Details["code"] == "common.rate_limited");
    }

    private static WorkstationEnrolment Request(string code, string csr, string name = "PC-01") =>
        new(code, csr, name, "win32", "10.0.26100", "1.4.0", Guid.NewGuid().ToString());

    private static string Csr(ECDsa key) => new CertificateRequest("CN=PC-01", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

    /// <summary>A CSR whose signature does not match its content (one byte of the request info changed).</summary>
    private static string Tampered(ECDsa key)
    {
        var der = new CertificateRequest("CN=PC-01", key, HashAlgorithmName.SHA256).CreateSigningRequest();
        var index = der.AsSpan().IndexOf("PC-01"u8);
        der[index] = (byte)'Q';
        return PemEncoding.WriteString("CERTIFICATE REQUEST", der);
    }

    private static IReadOnlyList<string> Fields<T>(Kernel.Results.Result<T> result) => [.. result.Error.FieldErrors.Select(f => f.Path)];

    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$")]
    private static partial Regex CodePattern();

    private async Task<EnrolledWorkstation> EnrollAsync(ECDsa key)
    {
        var code = (await _service.CreateEnrolmentCodeAsync(null, 60, _admin, Ct)).Value;
        return (await _service.EnrollAsync(Request(code.Code, Csr(key)), Ct)).Value;
    }

    private async Task RefusedAsync(X509Certificate2 certificate) =>
        (await _service.AuthenticateAsync(certificate, null, Ct)).Error.Code.Value.ShouldBe("identity.signin.workstation_certificate_invalid");

    private async Task SetSerialAsync(Guid id, string serial)
    {
        await using var db = await _harness.DbFactory.CreateDbContextAsync(Ct);
        (await db.Workstations.SingleAsync(w => w.Id == id, Ct)).CertificateSerial = serial;
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Runs <see cref="BeforeConsume"/> once, when the enrolment starts the transaction that consumes the code: after it has
    /// read the code, before its UPDATE (SQLite takes the write lock at BEGIN, so the other writer goes just before it).
    /// </summary>
    private sealed class RaceInterceptor : DbTransactionInterceptor
    {
        private int _fired;

        public Action? BeforeConsume { get; set; }

        public bool Fired => _fired == 1;

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (BeforeConsume is { } action && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                action();
            }

            return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
        }
    }
}
