using System.Security.Cryptography;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>That a chip has the key it shows.</summary>
internal static class ChipProof
{
    /// <summary>Names a key after it has signed a random value.</summary>
    /// <param name="key">The public part of the key.</param>
    /// <param name="sign">Lets the chip sign a SHA-256 hash.</param>
    /// <returns>The reading.</returns>
    public static ChipReading Of(ECDsa key, Func<byte[], byte[]> sign)
    {
        var hash = RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes);
        return key.VerifyHash(hash, sign(hash))
            ? new ChipReading(ChipState.Present, NodeFootprint.ChipKeyOf(key.ExportSubjectPublicKeyInfo()))
            : throw new CryptographicException("The chip signed with another key than it shows.");
    }
}
