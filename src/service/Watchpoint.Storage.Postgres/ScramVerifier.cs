using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Storage.Postgres;

/// <summary>
/// What PostgreSQL keeps of a password (SCRAM-SHA-256, RFC 5802 and 7677). Made here, so that the password itself is in no statement and in no log of
/// the database.
/// </summary>
internal static class ScramVerifier
{
    /// <summary>The count that PostgreSQL uses itself.</summary>
    private const int Iterations = 4096;

    /// <summary>The verifier of a password.</summary>
    /// <param name="password">The password: ASCII only, since other characters would have to be normalised first.</param>
    /// <param name="salt">The salt; <see langword="null"/> for a random one.</param>
    /// <returns>The text for <c>ALTER ROLE … PASSWORD</c>; letters, digits and <c>+ / = $ : -</c>.</returns>
    public static string Of(string password, byte[]? salt = null)
    {
        if (!Ascii.IsValid(password))
        {
            throw new ArgumentException("Only ASCII characters.", nameof(password));
        }

        salt ??= RandomNumberGenerator.GetBytes(16);
        var salted = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        var stored = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var server = HMACSHA256.HashData(salted, "Server Key"u8);
        return string.Create(CultureInfo.InvariantCulture, $"SCRAM-SHA-256${Iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(stored)}:{Convert.ToBase64String(server)}");
    }
}
