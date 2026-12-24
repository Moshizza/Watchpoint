using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>Workstation endpoints and the desktop certificate sign-in (spec DSK §11.1, API §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class WorkstationEndpointTests
{
    private const int DesktopPort = 8444;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_056_Workstation_endpoints_permissions_validation_and_answers()
    {
        var workstations = new FakeWorkstations();
        var auth = new FakeAuthentication();
        var creator = UserId.New();
        await using var host = await StartAsync(workstations, auth, creator);
        using var admin = host.ClientFor(admin: true);
        using var user = host.ClientFor(admin: false);

        // Codes: administrators only (the M1–M2 fallback for admin.*); validity defaults to 60 minutes.
        (await user.PostAsJsonAsync("/api/v1/workstations/enrolment-codes", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var created = await admin.PostAsJsonAsync("/api/v1/workstations/enrolment-codes", new { name = "Lobby" }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var code = await Json(created);
        code.GetProperty("code").GetString().ShouldBe("ABCD-EFGH-JKMN");
        code.TryGetProperty("expiresAt", out _).ShouldBeTrue();
        workstations.Codes.ShouldHaveSingleItem().ShouldBe(("Lobby", 60));
        (await admin.PostAsJsonAsync("/api/v1/workstations/enrolment-codes", new { validMinutes = 4 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Enrolment: anonymous; answers 201 or the service's error; the caller's address goes to the rate limit.
        var body = new { code = "ABCDEFGHJKMN", csr = "-----BEGIN CERTIFICATE REQUEST-----", name = "PC-1", os = "linux", osVersion = "6.8", shellVersion = "1.4.0", clientInstanceId = Guid.NewGuid() };
        var enrolled = await host.Client.PostAsJsonAsync("/api/v1/workstations/enroll", body, Ct);
        enrolled.StatusCode.ShouldBe(HttpStatusCode.Created);
        var answer = await Json(enrolled);
        answer.GetProperty("workstationId").GetGuid().ShouldBe(FakeWorkstations.Id);
        answer.GetProperty("certificatePem").GetString().ShouldStartWith("-----BEGIN CERTIFICATE-----");
        answer.TryGetProperty("notAfter", out _).ShouldBeTrue();
        var request = workstations.Enrolments.ShouldHaveSingleItem();
        (request.Code, request.Name, request.Os, request.OsVersion, request.ShellVersion).ShouldBe(("ABCDEFGHJKMN", "PC-1", "linux", "6.8", "1.4.0"));
        workstations.NextEnrolment = WorkstationErrors.InvalidCode();
        await ProblemTests.ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/workstations/enroll", body, Ct), HttpStatusCode.BadRequest, "workstation.enrol.invalid_code");

        // List: view permission; enrolledBy is the creator's login (null once the user is gone).
        (await user.GetAsync("/api/v1/workstations", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var listed = (await Json(await admin.GetAsync("/api/v1/workstations", Ct))).EnumerateArray().ToList();
        listed.Count.ShouldBe(2);
        listed[0].GetProperty("enrolledBy").GetString().ShouldBe("site.admin");
        listed[0].GetProperty("certificateNotAfter").ValueKind.ShouldBe(JsonValueKind.String);
        listed[0].GetProperty("revokedAt").ValueKind.ShouldBe(JsonValueKind.Null);
        listed[1].GetProperty("enrolledBy").ValueKind.ShouldBe(JsonValueKind.Null);

        // Revoke: manage permission; 204 / 404.
        (await user.PostAsync($"/api/v1/workstations/{FakeWorkstations.Id}/revoke", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/v1/workstations/{FakeWorkstations.Id}/revoke", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        workstations.Revoked.ShouldBe([FakeWorkstations.Id]);
        await ProblemTests.ProblemOf(await admin.PostAsync($"/api/v1/workstations/{Guid.NewGuid()}/revoke", null, Ct), HttpStatusCode.NotFound, "workstation.not_found");

        // Kiosk exit check: anonymous, 204 or 403, no session.
        (await host.Client.PostAsJsonAsync("/api/v1/workstations/kiosk-exit-check", new { login = "site.admin", password = "right" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemTests.ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/workstations/kiosk-exit-check", new { login = "site.admin", password = "wrong" }, Ct),
            HttpStatusCode.Forbidden, "identity.kiosk.exit_refused");
        auth.KioskChecks.Select(c => c.Login).ShouldBe(["site.admin", "site.admin"]);
    }

    [Fact]
    public async Task API_U_057_Desktop_sign_in_only_on_the_mTLS_listener_with_an_accepted_certificate()
    {
        var workstations = new FakeWorkstations();
        var auth = new FakeAuthentication();
        await using var host = await StartAsync(workstations, auth, UserId.New());
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=" + FakeWorkstations.Id, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var body = new { login = "op", password = "pw", clientKind = "desktop", clientInstanceId = "inst-1", workstationId = "SPOOFED", side = "configuration" };

        // Off the listener the path does not exist; on it, nothing else does.
        await ProblemTests.ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/auth/desktop/sign-in", body, Ct), HttpStatusCode.NotFound, "common.not_found");
        using (var other = Listener(HttpMethod.Get, "/api/v1/system/info"))
        {
            await ProblemTests.ProblemOf(await host.Client.SendAsync(other, Ct), HttpStatusCode.NotFound, "common.not_found");
        }

        using (var signIn = Listener(HttpMethod.Post, "/api/v1/auth/sign-in", body))
        {
            await ProblemTests.ProblemOf(await host.Client.SendAsync(signIn, Ct), HttpStatusCode.NotFound, "common.not_found");
        }

        // No certificate, or a refused one: 401 without detail.
        using (var none = Listener(HttpMethod.Post, "/api/v1/auth/desktop/sign-in", body))
        {
            await ProblemTests.ProblemOf(await host.Client.SendAsync(none, Ct), HttpStatusCode.Unauthorized, "identity.signin.workstation_certificate_invalid");
        }

        workstations.Accept = false;
        using (var refused = Listener(HttpMethod.Post, "/api/v1/auth/desktop/sign-in", body, certificate))
        {
            await ProblemTests.ProblemOf(await host.Client.SendAsync(refused, Ct), HttpStatusCode.Unauthorized, "identity.signin.workstation_certificate_invalid");
        }

        auth.SignIns.ShouldBeEmpty();

        // Accepted: the ordinary sign-in answer, verified, with the workstation id of the certificate.
        workstations.Accept = true;
        using (var accepted = Listener(HttpMethod.Post, "/api/v1/auth/desktop/sign-in", body, certificate))
        {
            var response = await host.Client.SendAsync(accepted, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await Json(response)).GetProperty("next").GetString().ShouldBe("mfa");
        }

        var client = auth.SignIns.ShouldHaveSingleItem().Client;
        client.Kind.ShouldBe(ClientKind.Desktop);
        client.WorkstationVerified.ShouldBeTrue();
        client.WorkstationId.ShouldBe(FakeWorkstations.Id.ToString());
        client.Side.ShouldBe(SessionSide.Configuration);
        workstations.Checked.ShouldBe([certificate.Thumbprint, certificate.Thumbprint]); // the refused attempt, then the accepted one

        // Only the desktop client signs in there.
        using (var web = Listener(HttpMethod.Post, "/api/v1/auth/desktop/sign-in", body with { clientKind = "web" }, certificate))
        {
            (await ProblemTests.ProblemOf(await host.Client.SendAsync(web, Ct), HttpStatusCode.BadRequest, "common.validation.failed"))
                .GetProperty("errors")[0].GetProperty("path").GetString().ShouldBe("/clientKind");
        }

        // system/info advertises the port; a node without the listener omits it.
        (await Json(await host.Client.GetAsync("/api/v1/system/info", Ct))).GetProperty("desktopSignInPort").GetInt32().ShouldBe(DesktopPort);
        await using var plain = await ApiHost.StartAsync(_ => { });
        (await Json(await plain.Client.GetAsync("/api/v1/system/info", Ct))).TryGetProperty("desktopSignInPort", out _).ShouldBeFalse();
    }

    /// <summary>The test server has no TLS: a request "arrives" on the listener port, with the certificate, through test headers.</summary>
    private static Task<ApiHost> StartAsync(FakeWorkstations workstations, FakeAuthentication auth, UserId creator) =>
        ApiHost.StartAsync(_ => { }, services: s =>
        {
            s.AddSingleton<IWorkstationService>(workstations);
            s.AddSingleton(Implement<IAuthenticationService>(auth.Handle));
            s.AddSingleton(Implement<IUserDirectory>((method, args) => method.Name == nameof(IUserDirectory.Get)
                ? (UserId)args[0]! == FakeWorkstations.Creator ? Result.Success(NewUser(FakeWorkstations.Creator, "site.admin")) : (Result<User>)IdentityErrors.UserNotFound((UserId)args[0]!)
                : throw new NotSupportedException(method.Name)));
            _ = creator;
        }, before: app => app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Test-Listener", out _))
            {
                context.Connection.LocalPort = DesktopPort;
            }

            if (context.Request.Headers.TryGetValue("X-Test-Certificate", out var der))
            {
                context.Connection.ClientCertificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(der.ToString()));
            }

            return next(context);
        }), desktopSignInPort: DesktopPort);

    private static T Implement<T>(Func<MethodInfo, object?[], object?> handler)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, HandlerProxy>();
        ((HandlerProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    private static HttpRequestMessage Listener(HttpMethod method, string path, object? body = null, X509Certificate2? certificate = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-Listener", "1");
        if (certificate is not null)
        {
            request.Headers.Add("X-Test-Certificate", Convert.ToBase64String(certificate.RawData));
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private static User NewUser(UserId id, string login) => new(id, login, login, null, null, "en", null, UserKind.Person, true, true, AuthSource.Local, null, null,
        null, null, new HashSet<ClientKind>(), [], new SessionPolicy(0, TimeSpan.Zero, TimeSpan.FromHours(12)), MfaPolicy.Inherit, null, false, null, null, 1);

    private sealed class FakeWorkstations : IWorkstationService
    {
        public static readonly Guid Id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        public static readonly UserId Creator = UserId.New();

        public List<(string? Name, int Minutes)> Codes { get; } = [];

        public List<WorkstationEnrolment> Enrolments { get; } = [];

        public List<Guid> Revoked { get; } = [];

        public List<string> Checked { get; } = [];

        public Error? NextEnrolment { get; set; }

        public bool Accept { get; set; } = true;

        public Task<Result<EnrolmentCode>> CreateEnrolmentCodeAsync(string? name, int validMinutes, UserId actor, CancellationToken ct)
        {
            if (validMinutes < 5)
            {
                return Task.FromResult<Result<EnrolmentCode>>(Error.Validation("common.validation.failed", [FieldError.Create("/validMinutes", CommonErrorCodes.ValueOutOfRange)]));
            }

            Codes.Add((name, validMinutes));
            return Task.FromResult(Result.Success(new EnrolmentCode("ABCD-EFGH-JKMN", DateTimeOffset.UtcNow.AddMinutes(validMinutes))));
        }

        public Task<Result<EnrolledWorkstation>> EnrollAsync(WorkstationEnrolment request, CancellationToken ct)
        {
            Enrolments.Add(request);
            return Task.FromResult(NextEnrolment is { } error ? (Result<EnrolledWorkstation>)error
                : Result.Success(new EnrolledWorkstation(Id, "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n", DateTimeOffset.UtcNow.AddYears(2))));
        }

        public Task<IReadOnlyList<Workstation>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Workstation>>(
        [
            new Workstation(Id, "PC-1", "linux", "6.8", "1.4.0", DateTimeOffset.UtcNow, Creator, null, DateTimeOffset.UtcNow.AddYears(2), null),
            new Workstation(Guid.NewGuid(), "PC-2", "win32", null, "1.3.0", DateTimeOffset.UtcNow, UserId.New(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(2), DateTimeOffset.UtcNow),
        ]);

        public Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(Guid id, UserId actor, CancellationToken ct)
        {
            if (id != Id)
            {
                return Task.FromResult(Result.Failure(WorkstationErrors.NotFound(id)));
            }

            Revoked.Add(id);
            return Task.FromResult(Result.Success());
        }

        public Task<Result<Guid>> AuthenticateAsync(X509Certificate2 certificate, string? shellVersion, CancellationToken ct)
        {
            Checked.Add(certificate.Thumbprint);
            return Task.FromResult(Accept ? Result.Success(Id) : (Result<Guid>)WorkstationErrors.CertificateInvalid());
        }
    }

    private sealed class FakeAuthentication
    {
        public List<SignInRequest> SignIns { get; } = [];

        public List<(string Login, string Password)> KioskChecks { get; } = [];

        public object? Handle(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case nameof(IAuthenticationService.SignInLocalAsync):
                    SignIns.Add((SignInRequest)args[0]!);
                    return Task.FromResult(Result.Success<SignInOutcome>(new SignInOutcome.MfaRequired("mfa-token", ["totp"])));
                case nameof(IAuthenticationService.CheckKioskExitAsync):
                    KioskChecks.Add(((string)args[0]!, (string)args[1]!));
                    return Task.FromResult((string)args[1]! == "right" ? Result.Success() : Result.Failure(WorkstationErrors.KioskExitRefused()));
                default:
                    throw new NotSupportedException(method.Name);
            }
        }
    }

    /// <summary>An interface implemented by a handler (only the members a test calls).</summary>
    public class HandlerProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = (m, _) => throw new NotSupportedException(m.Name);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args ?? []);
    }
}
