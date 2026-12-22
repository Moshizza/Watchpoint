using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Email;

/// <summary>
/// The SMTP channel (spec NOT §8.1, MailKit): one session reused for up to <c>SessionMaxMessages</c> messages or <c>SessionMaxSeconds</c>
/// seconds; security <c>startTls</c> (default), <c>sslOnConnect</c>, or <c>none</c> only with the explicit flag; authentication none,
/// password or OAuth2 (secrets from SEC); TLS validation system, custom CA or pin. 5xx replies are permanent, the rest transient.
/// </summary>
internal sealed class SmtpChannel : INotificationChannel, IDisposable
{
    private readonly StoredChannel _channel;
    private readonly EmailSettings _settings;
    private readonly Func<ISmtpSession> _sessions;
    private readonly ISecretVault? _vault;
    private readonly OAuthTokenProvider? _oauth;
    private readonly IAttachmentSource? _attachments;
    private readonly long _maxAttachmentBytes;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ISmtpSession? _session;
    private int _sent;
    private DateTimeOffset _opened;

    public SmtpChannel(StoredChannel channel, Func<ISmtpSession> sessions, ISecretVault? vault, OAuthTokenProvider? oauth, IAttachmentSource? attachments,
        long maxAttachmentBytes, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        _settings = channel.Document.Email ?? throw new ArgumentException("Not an e-mail channel.", nameof(channel));
        _sessions = sessions;
        _vault = vault;
        _oauth = oauth;
        _attachments = attachments;
        _maxAttachmentBytes = maxAttachmentBytes;
        _time = time;
    }

    public ChannelKind Kind => ChannelKind.Email;

    public string InstanceId => _channel.Document.InstanceId;

    /// <summary>Gets the number of SMTP connections opened (diagnostics, tests).</summary>
    public int Connections { get; private set; }

    /// <summary>The MailKit socket options of a security mode; <see langword="null"/> when <c>none</c> is not explicitly allowed.</summary>
    public static SecureSocketOptions? SocketOptions(EmailSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Security switch
        {
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.None => settings.AllowInsecure ? SecureSocketOptions.None : null,
            _ => SecureSocketOptions.StartTls,
        };
    }

    public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var files = new List<AttachmentContent>();
        foreach (var file in message.Attachments ?? [])
        {
            if (_attachments is not null && await _attachments.ReadAsync(file, ct).ConfigureAwait(false) is { } content)
            {
                files.Add(content);
            }
        }

        var mime = MimeBuilder.Build(_settings, message, files, _maxAttachmentBytes, _time.GetUtcNow());
        if (_settings.MaxMessageBytes > 0)
        {
            using var measure = new MemoryStream();
            await mime.WriteToAsync(measure, ct).ConfigureAwait(false);
            if (measure.Length > _settings.MaxMessageBytes)
            {
                return DeliveryResult.Permanent("message.too_large");
            }
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await SessionAsync(ct).ConfigureAwait(false);
            var reply = await session.SendAsync(mime, ct).ConfigureAwait(false);
            _sent++;
            return DeliveryResult.Sent(mime.MessageId ?? reply);
        }
        catch (Exception ex) when (Classify(ex) is { } outcome)
        {
            Drop();
            if (ex is AuthenticationException)
            {
                _oauth?.Invalidate();
            }

            return new DeliveryResult(outcome, null, Describe(ex));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct)
    {
        var result = await SendAsync(new ChannelMessage(Guid.CreateVersion7(), address, address, "Watchpoint test message",
            "This is a test message from Watchpoint.", null, "en", NotificationPriority.Normal), ct).ConfigureAwait(false);
        return new ChannelTestResult(result.Outcome == DeliveryOutcome.Sent, result.Error ?? result.ProviderMessageId);
    }

    /// <summary>Classifies a failure: SMTP 5xx replies are permanent; 4xx, I/O, protocol, TLS and authentication problems are transient.</summary>
    public static DeliveryOutcome? Classify(Exception ex) => ex switch
    {
        SmtpCommandException command => (int)command.StatusCode >= 500 ? DeliveryOutcome.Permanent : DeliveryOutcome.Transient,
        InvalidOperationException { Message: "insecure" } => DeliveryOutcome.Permanent,
        SmtpProtocolException or IOException or SocketException or AuthenticationException or SslHandshakeException or ServiceNotConnectedException
            or ServiceNotAuthenticatedException or TimeoutException or InvalidOperationException => DeliveryOutcome.Transient,
        _ => null,
    };

    public void Dispose()
    {
        Drop();
        _gate.Dispose();
        _oauth?.Dispose();
    }

    private async Task<ISmtpSession> SessionAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_session is { IsConnected: true } open && _sent < _settings.SessionMaxMessages && now - _opened < TimeSpan.FromSeconds(_settings.SessionMaxSeconds))
        {
            return open;
        }

        if (_session is not null)
        {
            try
            {
                await _session.DisconnectAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (Classify(ex) is not null)
            {
                // the old session is gone anyway
            }

            Drop();
        }

        var options = SocketOptions(_settings) ?? throw new InvalidOperationException("insecure");
        var session = _sessions();
        try
        {
            await session.ConnectAsync(_settings.Host, _settings.Port, options, TlsValidation.Callback(_settings.Tls), ct).ConfigureAwait(false);
            switch (_settings.Authentication)
            {
                case SmtpAuthentication.Password:
                    await session.AuthenticateAsync(_settings.Username ?? _settings.From, await PasswordAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    break;
                case SmtpAuthentication.OAuth2 when _oauth is not null && _settings.OAuth is { } oauth:
                    await session.AuthenticateOAuth2Async(_settings.Username ?? _settings.From, await _oauth.GetAsync(oauth, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    break;
            }
        }
        catch
        {
            session.Dispose();
            throw;
        }

        _session = session;
        _sent = 0;
        _opened = now;
        Connections++;
        return session;
    }

    private async Task<string> PasswordAsync(CancellationToken ct)
    {
        if (_vault is null || _settings.Password is not { } id)
        {
            return string.Empty;
        }

        var read = await _vault.ReadAsync(id, new SecretOwner(NotificationsDbContext.ModuleName, _channel.Id), "notifications.smtp.password", ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var value, out var error))
        {
            throw new AuthenticationException("SMTP password unavailable: " + error.Code.Value);
        }

        using (value)
        {
            return value.UseAsString(s => s);
        }
    }

    private void Drop()
    {
        _session?.Dispose();
        _session = null;
    }

    private static string Describe(Exception ex) => ex switch
    {
        SmtpCommandException c => $"smtp {(int)c.StatusCode}: {c.Message}",
        InvalidOperationException { Message: "insecure" } => "security none is not allowed",
        _ => ex.GetType().Name + ": " + ex.Message,
    };
}
