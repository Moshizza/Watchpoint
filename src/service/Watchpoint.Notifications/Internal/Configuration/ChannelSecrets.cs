using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Configuration;

/// <summary>
/// The passwords, tokens and keys of channels (spec NOT §7.1): sent once with the channel, by the path of their field, and kept in the vault. The document
/// only has their ids, and no answer ever has a value. A new value is a new secret: until the channel is saved, the old one stays in use.
/// </summary>
internal sealed class ChannelSecrets(ISecretVault? vault)
{
    private const int Longest = 4096;

    private static SecretOwner Owner(Guid channel) => new(NotificationsDbContext.ModuleName, channel);

    /// <summary>Puts the values in the vault and their ids in the document.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="document">The document.</param>
    /// <param name="values">The values by field, e.g. <c>/sms/secret</c>.</param>
    /// <param name="created">Receives what was stored: to delete when the channel is not saved.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The document, or the problem.</returns>
    public async Task<Result<ChannelDocument>> StoreAsync(Guid channel, ChannelDocument document, IReadOnlyDictionary<string, string> values, List<SecretId> created, CancellationToken ct)
    {
        foreach (var (path, value) in values)
        {
            if (string.IsNullOrEmpty(value) || value.Length > Longest || With(document, path, default) is null)
            {
                return Error.Validation(NotificationErrors.ChannelInvalid, [FieldError.Create("/secrets", ErrorCode.FromTrusted(NotificationErrors.ChannelInvalid), ("reason", "secret"))]);
            }

            if (vault is null)
            {
                return Error.Unavailable(NotificationErrors.ChannelUnavailable);
            }

            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                var stored = await vault.CreateAsync($"notifications.channel.{channel:N}{path.Replace('/', '.')}.{Guid.NewGuid():N}", SecretKind.Password, Owner(channel), bytes, null, ct).ConfigureAwait(false);
                if (!stored.TryGetValue(out var id, out var error))
                {
                    return error;
                }

                created.Add(id);
                document = With(document, path, id)!;
            }
            finally
            {
                Array.Clear(bytes);
            }
        }

        return document;
    }

    /// <summary>Deletes secrets of a channel.</summary>
    public async Task DeleteAsync(Guid channel, IEnumerable<SecretId> secrets, CancellationToken ct)
    {
        foreach (var secret in secrets)
        {
            if (vault is not null)
            {
                await vault.DeleteAsync(secret, Owner(channel), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The secrets a document names.</summary>
    public static IReadOnlyList<SecretId> Of(ChannelDocument? document) => [.. Fields(document).Select(f => f.Secret).OfType<SecretId>()];

    /// <summary>
    /// The stored secrets that a change would send to another address than the one they were entered for. Whoever may edit a channel must not get its
    /// password that way: it has to be entered again.
    /// </summary>
    /// <param name="before">The channel as it is stored.</param>
    /// <param name="after">The channel as it is to be.</param>
    /// <param name="entered">The secrets that came with the change.</param>
    /// <returns>A problem for each.</returns>
    public static IReadOnlyList<DocumentProblem> AskAgain(ChannelDocument? before, ChannelDocument after, IReadOnlyCollection<SecretId> entered)
    {
        var stored = Fields(before).ToDictionary(f => f.Path);
        return
        [
            .. Fields(after).Where(f => f.Secret is { } secret && !entered.Contains(secret) && !(stored.TryGetValue(f.Path, out var old) && old.Secret == secret && old.Target == f.Target))
                .Select(f => new DocumentProblem(f.Path, NotificationErrors.ChannelInvalid, "enter_again")),
        ];
    }

    /// <summary>The fields with a secret, and where each is used: scheme, host, port, and whether a line without encryption is allowed.</summary>
    private static IEnumerable<(string Path, SecretId? Secret, string Target)> Fields(ChannelDocument? d)
    {
        if (d?.Email is { } e)
        {
            var server = $"{e.Security} {e.Host}:{e.Port} {e.AllowInsecure}".ToUpperInvariant();
            yield return ("/email/password", e.Password, server);
            if (e.OAuth is { } o)
            {
                // The token that the secret gives goes to the mail server.
                var target = server + " " + Origin(o.TokenEndpoint ?? o.Provider);
                yield return ("/email/oAuth/clientSecret", o.ClientSecret, target);
                yield return ("/email/oAuth/refreshToken", o.RefreshToken, target);
            }
        }

        if (d?.Webhook is { } w)
        {
            yield return ("/webhook/signingSecret", w.SigningSecret, $"{Origin(w.Url)} {w.AllowHttp}");
        }

        if (d?.Sms is { } s)
        {
            var target = $"{s.Provider} {Origin(s.Url is null ? null : SmsText.Fill(s.Url, SmsText.Samples, json: false))} {s.AllowHttp} {s.Modem?.Node} {s.Modem?.Port} {s.Modem?.Host}:{s.Modem?.TcpPort}";
            yield return ("/sms/secret", s.Secret, target);
            yield return ("/sms/signingSecret", s.SigningSecret, target);
        }
    }

    private static string? Origin(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : url;

    /// <summary>The document with a secret at a path, or <see langword="null"/> when it has no such field.</summary>
    private static ChannelDocument? With(ChannelDocument d, string path, SecretId id) => path switch
    {
        "/email/password" when d.Email is { } e => d with { Email = e with { Password = id } },
        "/email/oAuth/clientSecret" when d.Email is { OAuth: { } o } e => d with { Email = e with { OAuth = o with { ClientSecret = id } } },
        "/email/oAuth/refreshToken" when d.Email is { OAuth: { } o } e => d with { Email = e with { OAuth = o with { RefreshToken = id } } },
        "/webhook/signingSecret" when d.Webhook is { } w => d with { Webhook = w with { SigningSecret = id } },
        "/sms/secret" when d.Sms is { } s => d with { Sms = s with { Secret = id } },
        "/sms/signingSecret" when d.Sms is { } s => d with { Sms = s with { SigningSecret = id } },
        _ => null,
    };
}
