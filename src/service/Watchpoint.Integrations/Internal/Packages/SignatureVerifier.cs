using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Packages;

/// <summary>
/// Verifies <c>signature.sig</c> (spec IRT §4.4): an Ed25519 signature of the exact bytes of <c>manifest.json</c> by a
/// trusted key. The manifest lists the SHA-256 of every file, so the signature covers the whole package.
/// </summary>
internal sealed class SignatureVerifier(TrustedKeys keys)
{
    public const string SignatureFile = PackageTrust.SignatureFile;

    /// <summary>Verifies the package in <paramref name="packageDir"/>.</summary>
    /// <returns>Whether the key is a development key; or <c>irt.package.unsigned</c> / <c>signature_invalid</c> / <c>untrusted_key</c>.</returns>
    public Result<bool> Verify(string packageDir, ReadOnlySpan<byte> manifestBytes)
    {
        var failure = PackageTrust.VerifySignature(packageDir, manifestBytes,
            id => keys.Find(id) is { } k ? new PackageKey(k.KeyId, k.PublicKey, k.Development, k.NotBefore, k.NotAfter) : null, out var key, out var keyId);
        return failure switch
        {
            SignatureFailure.None => key!.Development,
            SignatureFailure.NoSignature => Error.Create(ErrorKind.Validation, IntegrationErrors.PackageUnsigned),
            SignatureFailure.Malformed => Invalid("malformed"),
            SignatureFailure.UntrustedKey => Error.Create(ErrorKind.Validation, IntegrationErrors.PackageUntrustedKey, ("keyId", keyId)),
            _ => Invalid("mismatch"),
        };
    }

    private static Error Invalid(string reason) =>
        Error.Create(ErrorKind.Validation, IntegrationErrors.PackageSignatureInvalid, ("reason", reason));
}
