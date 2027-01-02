using System.Globalization;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.CheckIn;

/// <summary>Reads an answer as the product does, with the product's own keys. Only a test has others.</summary>
internal sealed record ProductAnswerReader(Func<string, Result<CheckInAnswer>> Read);

/// <summary>
/// The key with which the portal signs its answers to check-ins (spec LPT §8). It is not the signer's: an answer is given by a machine to whoever
/// asks, and this key makes no licence.
/// </summary>
internal sealed partial class AnswerKey(IOptions<PortalOptions> options, ProductAnswerReader product, ILogger<AnswerKey> logger)
{
    private readonly CheckInOptions _options = options.Value.CheckIn;
    private readonly Lazy<byte[]?> _key = new(() => Load(options.Value.CheckIn, product, logger));

    /// <summary>Gets whether an answer can be signed that the product accepts.</summary>
    public bool IsReady => _key.Value is not null;

    public string Sign(CheckInAnswer answer) => CheckInAnswerDocument.Sign(answer, _options.KeyId, _key.Value ?? throw new InvalidOperationException("There is no key for answers."));

    /// <summary>The public half in base64, also while the product does not have it yet.</summary>
    public string PublicHalf() => Convert.ToBase64String(Signatures.PublicKeyOf(Convert.FromBase64String(_options.Key.Trim())));

    private static byte[]? Load(CheckInOptions options, ProductAnswerReader product, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(options.Key) || options.KeyId.Length == 0)
        {
            LogMissing(logger);
            return null;
        }

        try
        {
            var key = Convert.FromBase64String(options.Key.Trim());
            var probe = new CheckInAnswer("probe", "probe", 1, TimeProvider.System.GetUtcNow().UtcDateTime.ToString(CheckInAnswerDocument.TimeFormat, CultureInfo.InvariantCulture), "probe", null, false, false);
            if (product.Read(CheckInAnswerDocument.Sign(probe, options.KeyId, key)).IsSuccess)
            {
                return key;
            }
        }
        catch (FormatException)
        {
            // No key: told below, without what was there.
        }

        LogRefused(logger, options.KeyId);
        return null;
    }

    [LoggerMessage(6031, LogLevel.Warning, "No check-in is answered: no key for answers is set (Portal:CheckIn)")]
    private static partial void LogMissing(ILogger logger);

    [LoggerMessage(6032, LogLevel.Critical, "No check-in is answered: the product does not accept the key {KeyId}")]
    private static partial void LogRefused(ILogger logger, string keyId);
}
