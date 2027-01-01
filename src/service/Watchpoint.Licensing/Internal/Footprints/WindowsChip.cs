using System.Runtime.Versioning;
using System.Security.Cryptography;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>
/// The chip through Windows' own provider for it (ADR-005). Windows stores the key, in a form that only this chip can use; it belongs to the machine and
/// not to the account of the service.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsChip(bool inUse = WindowsChip.InUse, string name = "Watchpoint licence 1") : IChip
{
    /// <summary>Off until it was tried with a real chip: the row "The key in the chip on Windows" in <c>Architecture/tests/real-machines.md</c> says what to look at.</summary>
    public const bool InUse = false;

    private static readonly CngProvider _provider = new("Microsoft Platform Crypto Provider");

    public ChipReading Read()
    {
        if (!inUse)
        {
            return new ChipReading(ChipState.NotSupported);
        }

        using var key = CngKey.Exists(name, _provider, CngKeyOpenOptions.MachineKey)
            ? CngKey.Open(name, _provider, CngKeyOpenOptions.MachineKey)
            : CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = _provider,
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                KeyUsage = CngKeyUsages.Signing,
                ExportPolicy = CngExportPolicies.None,
            });
        using var signer = new ECDsaCng(key);
        using var shown = ECDsa.Create(signer.ExportParameters(includePrivateParameters: false));
        return ChipProof.Of(shown, signer.SignHash);
    }
}
