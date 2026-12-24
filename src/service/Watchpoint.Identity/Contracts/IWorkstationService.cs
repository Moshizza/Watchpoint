using System.Security.Cryptography.X509Certificates;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>
/// Desktop workstations: one-time enrolment codes, enrolment with a certificate signed by the site CA, the revocation list
/// and the certificate check of the desktop mTLS sign-in (spec IDN §12.1, DSK §11.1).
/// </summary>
public interface IWorkstationService
{
    /// <summary>Creates a one-time enrolment code (audited); only its hash is stored.</summary>
    /// <param name="name">Optional workstation name given by the administrator (≤ 100 characters).</param>
    /// <param name="validMinutes">Validity in minutes, 5…1440.</param>
    /// <param name="actor">The administrator creating the code (the future <c>enrolledBy</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The code, shown once, or a validation error.</returns>
    Task<Result<EnrolmentCode>> CreateEnrolmentCodeAsync(string? name, int validMinutes, UserId actor, CancellationToken ct);

    /// <summary>Enrols a workstation: consumes the code and issues its client certificate (anonymous caller).</summary>
    /// <param name="request">The enrolment request.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The workstation and its certificate, or <c>workstation.enrol.invalid_code</c> / <c>invalid_csr</c>, or <c>common.rate_limited</c>.</returns>
    Task<Result<EnrolledWorkstation>> EnrollAsync(WorkstationEnrolment request, CancellationToken ct);

    /// <summary>Lists the workstations, revoked ones included, newest enrolment first.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The workstations.</returns>
    Task<IReadOnlyList<Workstation>> ListAsync(CancellationToken ct);

    /// <summary>The names of workstations, revoked ones included, for an answer that carries a record with their ids in it (e.g. an alarm's timeline).</summary>
    /// <param name="ids">The workstations; none asks the database nothing.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The name by id; an unknown id is missing.</returns>
    Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Revokes a workstation: its certificate is refused from then on and its sessions are revoked (audited).</summary>
    /// <param name="id">The workstation.</param>
    /// <param name="actor">The administrator.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success (also when already revoked), or <c>workstation.not_found</c>.</returns>
    Task<Result> RevokeAsync(Guid id, UserId actor, CancellationToken ct);

    /// <summary>
    /// Checks a client certificate presented to the desktop sign-in listener: chain to the site CA, validity, client usage,
    /// a known workstation that is not revoked and whose recorded serial number it carries. Updates the workstation's last
    /// seen time and shell version when accepted.
    /// </summary>
    /// <param name="certificate">The presented certificate.</param>
    /// <param name="shellVersion">The shell version the client reports, if any (≤ 50 characters).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The workstation id, or <c>identity.signin.workstation_certificate_invalid</c> whatever the reason.</returns>
    Task<Result<Guid>> AuthenticateAsync(X509Certificate2 certificate, string? shellVersion, CancellationToken ct);
}

/// <summary>A new enrolment code.</summary>
/// <param name="Code">The code as shown: <c>XXXX-XXXX-XXXX</c> (Crockford base32).</param>
/// <param name="ExpiresAt">When it stops being accepted.</param>
public sealed record EnrolmentCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>An enrolment request from a desktop shell.</summary>
/// <param name="Code">The code, canonical or as shown (separators, case and Crockford look-alikes are normalised).</param>
/// <param name="CsrPem">The PKCS#10 request (PEM) of the workstation's ECDSA P-256 key.</param>
/// <param name="Name">Machine name (≤ 100 characters), used when the code has no name.</param>
/// <param name="Os">Operating system: <c>win32</c>, <c>linux</c> or <c>darwin</c>.</param>
/// <param name="OsVersion">Operating system version (≤ 100 characters).</param>
/// <param name="ShellVersion">Desktop shell version (≤ 50 characters).</param>
/// <param name="ClientInstanceId">The shell's client instance id (uuid).</param>
/// <param name="RemoteIp">The caller's address, for the sign-in rate limit (IDN §7.1).</param>
public sealed record WorkstationEnrolment(string Code, string CsrPem, string Name, string Os, string? OsVersion, string ShellVersion, string ClientInstanceId,
    System.Net.IPAddress? RemoteIp = null);

/// <summary>An enrolled workstation and its certificate.</summary>
/// <param name="WorkstationId">The new workstation id (the certificate's common name).</param>
/// <param name="CertificatePem">The client certificate (PEM, public part).</param>
/// <param name="NotAfter">End of the certificate's validity.</param>
public sealed record EnrolledWorkstation(Guid WorkstationId, string CertificatePem, DateTimeOffset NotAfter);

/// <summary>A workstation as listed for administrators.</summary>
/// <param name="Id">Workstation id.</param>
/// <param name="Name">Name.</param>
/// <param name="Os">Operating system.</param>
/// <param name="OsVersion">Operating system version.</param>
/// <param name="ShellVersion">Last known shell version.</param>
/// <param name="EnrolledAt">Enrolment time.</param>
/// <param name="EnrolledBy">The user who created the enrolment code.</param>
/// <param name="LastSeenAt">Last accepted certificate sign-in.</param>
/// <param name="CertificateNotAfter">End of the certificate's validity.</param>
/// <param name="RevokedAt">Revocation time, if revoked.</param>
public sealed record Workstation(Guid Id, string Name, string Os, string? OsVersion, string ShellVersion, DateTimeOffset EnrolledAt, UserId EnrolledBy,
    DateTimeOffset? LastSeenAt, DateTimeOffset CertificateNotAfter, DateTimeOffset? RevokedAt);

/// <summary>Errors of the workstation service (spec IDN §13).</summary>
public static class WorkstationErrors
{
    /// <summary>Validation: unknown, used or expired enrolment code (one answer for the three).</summary>
    /// <returns>The error.</returns>
    public static Error InvalidCode() => Error.Create(ErrorKind.Validation, "workstation.enrol.invalid_code");

    /// <summary>Validation: unreadable CSR, bad self-signature or a key other than ECDSA P-256.</summary>
    /// <returns>The error.</returns>
    public static Error InvalidCsr() => Error.Create(ErrorKind.Validation, "workstation.enrol.invalid_csr");

    /// <summary>NotFound: unknown workstation.</summary>
    /// <param name="id">The id asked for.</param>
    /// <returns>The error.</returns>
    public static Error NotFound(Guid id) => Error.Create(ErrorKind.NotFound, "workstation.not_found", ("id", id.ToString()));

    /// <summary>Unauthenticated: the desktop sign-in certificate is refused; carries no detail.</summary>
    /// <returns>The error.</returns>
    public static Error CertificateInvalid() => Error.Create(ErrorKind.Unauthenticated, "identity.signin.workstation_certificate_invalid");

    /// <summary>Forbidden: the kiosk exit check is refused; carries no detail.</summary>
    /// <returns>The error.</returns>
    public static Error KioskExitRefused() => Error.Create(ErrorKind.Forbidden, "identity.kiosk.exit_refused");
}
