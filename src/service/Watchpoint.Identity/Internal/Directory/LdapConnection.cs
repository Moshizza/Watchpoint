using System.Formats.Asn1;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Identity.Internal.Directory;

/// <summary>Search scope (RFC 4511 §4.5.1.2).</summary>
internal enum LdapScope
{
    Base = 0,
    OneLevel = 1,
    Subtree = 2,
}

/// <summary>An entry returned by a search; attribute names are case-insensitive.</summary>
/// <param name="Dn">The entry DN.</param>
/// <param name="Attributes">The attribute values (raw bytes).</param>
internal sealed record LdapEntry(string Dn, IReadOnlyDictionary<string, IReadOnlyList<byte[]>> Attributes)
{
    /// <summary>All values of an attribute as UTF-8 strings.</summary>
    public IReadOnlyList<string> Strings(string attribute) =>
        Attributes.TryGetValue(attribute, out var values) ? values.Select(v => Encoding.UTF8.GetString(v)).ToList() : [];

    /// <summary>The first value of an attribute as a UTF-8 string, or null.</summary>
    public string? First(string attribute) => Strings(attribute) is { Count: > 0 } list ? list[0] : null;
}

/// <summary>Result of a search: the LDAP result code and the entries received.</summary>
internal sealed record LdapSearchResult(int ResultCode, IReadOnlyList<LdapEntry> Entries);

/// <summary>LDAP result codes used by the authenticator (RFC 4511 Appendix A).</summary>
internal static class LdapResultCodes
{
    public const int Success = 0;
    public const int SizeLimitExceeded = 4;
    public const int NoSuchObject = 32;
    public const int InvalidCredentials = 49;
}

/// <summary>A connection that failed at the transport level (connect, TLS, timeout, closed): the next server is tried.</summary>
internal sealed class LdapTransportException : Exception
{
    public LdapTransportException()
    {
    }

    public LdapTransportException(string message)
        : base(message)
    {
    }

    public LdapTransportException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>One LDAP connection (bind, search).</summary>
internal interface ILdapConnection : IAsyncDisposable
{
    /// <summary>Simple bind (RFC 4511 §4.2). Never call it with an empty password (that is an unauthenticated bind).</summary>
    /// <returns>The LDAP result code.</returns>
    Task<int> BindAsync(string dn, string password, CancellationToken ct);

    /// <summary>Searches; the filter is in RFC 4515 string form with values already escaped.</summary>
    Task<LdapSearchResult> SearchAsync(string baseDn, LdapScope scope, string filter, IReadOnlyList<string> attributes, int sizeLimit, CancellationToken ct);
}

/// <summary>Opens connections; replaced by a fake in unit tests.</summary>
internal interface ILdapConnector
{
    /// <summary>Connects to a server with the provider's transport security.</summary>
    /// <exception cref="LdapTransportException">The server cannot be reached or its certificate is refused.</exception>
    Task<ILdapConnection> ConnectAsync(Uri server, LdapProviderSettings settings, CancellationToken ct);
}

/// <summary>
/// Managed LDAPv3 client (RFC 4511, BER through <see cref="AsnWriter"/>/<see cref="AsnReader"/>): simple bind, search,
/// StartTLS. Certificates are checked by <see cref="SslStream"/> against the system store, or the provider's CA, plus the
/// optional SPKI pin — the same way on every OS. Timeouts: connect 5 s, each operation 10 s (spec IDN §8).
/// </summary>
internal sealed class LdapWireConnector : ILdapConnector
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public async Task<ILdapConnection> ConnectAsync(Uri server, LdapProviderSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(settings);
        var ldaps = string.Equals(server.Scheme, "ldaps", StringComparison.OrdinalIgnoreCase);
        var port = server.IsDefaultPort || server.Port <= 0 ? (ldaps ? 636 : 389) : server.Port;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(server.Host, port, timeout.Token).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            if (settings.Tls == LdapTlsMode.Ldaps)
            {
                stream = await AuthenticateTlsAsync(stream, server.Host, settings, timeout.Token).ConfigureAwait(false);
            }

            var connection = new LdapWireConnection(tcp, stream);
            if (settings.Tls == LdapTlsMode.StartTls)
            {
                await connection.StartTlsAsync(s => AuthenticateTlsAsync(s, server.Host, settings, timeout.Token), timeout.Token).ConfigureAwait(false);
            }

            return connection;
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException or LdapTransportException or AsnContentException)
        {
            tcp.Dispose();
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }

            throw ex as LdapTransportException ?? new LdapTransportException("Connection to the directory server failed.", ex);
        }
    }

    private static async Task<Stream> AuthenticateTlsAsync(Stream inner, string host, LdapProviderSettings settings, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false, (_, certificate, chain, errors) => ValidateCertificate(certificate, chain, errors, settings));
        // No TLS resumption: a resumed session skips the certificate callback, so a changed CA or pin would not apply.
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, AllowTlsResume = false }, ct).ConfigureAwait(false);
        return ssl;
    }

    /// <summary>
    /// Server certificate check: the host name must match; the chain must end in the system store, or in the provider's
    /// CA when one is configured; and the public key must match the pin when one is configured.
    /// </summary>
    internal static bool ValidateCertificate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, LdapProviderSettings settings)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0 || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return false;
        }

        using var leaf = new X509Certificate2(certificate);
        if (!string.IsNullOrWhiteSpace(settings.CaCertificatePem))
        {
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            var roots = new X509Certificate2Collection();
            roots.ImportFromPem(settings.CaCertificatePem);
            custom.ChainPolicy.CustomTrustStore.AddRange(roots);
            if (chain is not null)
            {
                foreach (var element in chain.ChainElements)
                {
                    custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }

            var built = custom.Build(leaf);
            foreach (var root in roots)
            {
                root.Dispose();
            }

            if (!built)
            {
                return false;
            }
        }
        else if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        return settings.CertificatePin is not { Length: > 0 } pin || PinMatches(leaf, pin);
    }

    internal static bool PinMatches(X509Certificate2 certificate, string pin)
    {
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var actual = SHA256.HashData(spki);
        Span<byte> expected = stackalloc byte[32];
        return Convert.TryFromBase64String(pin, expected, out var written) && written == 32 && CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>One LDAPv3 connection over a stream. Operations are sequential (one outstanding request).</summary>
internal sealed class LdapWireConnection : ILdapConnection
{
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private const int MaxMessageSize = 4 * 1024 * 1024;
    private const string StartTlsOid = "1.3.6.1.4.1.1466.20037";

    private static readonly Asn1Tag BindRequestTag = new(TagClass.Application, 0, true);
    private static readonly Asn1Tag BindResponseTag = new(TagClass.Application, 1, true);
    private static readonly Asn1Tag UnbindRequestTag = new(TagClass.Application, 2, false);
    private static readonly Asn1Tag SearchRequestTag = new(TagClass.Application, 3, true);
    private static readonly Asn1Tag SearchEntryTag = new(TagClass.Application, 4, true);
    private static readonly Asn1Tag SearchDoneTag = new(TagClass.Application, 5, true);
    private static readonly Asn1Tag SearchReferenceTag = new(TagClass.Application, 19, true);
    private static readonly Asn1Tag ExtendedRequestTag = new(TagClass.Application, 23, true);
    private static readonly Asn1Tag ExtendedResponseTag = new(TagClass.Application, 24, true);

    private readonly TcpClient _tcp;
    private Stream _stream;
    private int _messageId;

    public LdapWireConnection(TcpClient tcp, Stream stream)
    {
        _tcp = tcp;
        _stream = stream;
    }

    internal async Task StartTlsAsync(Func<Stream, Task<Stream>> authenticate, CancellationToken ct)
    {
        var id = NextId();
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(ExtendedRequestTag))
            {
                writer.WriteOctetString(Encoding.ASCII.GetBytes(StartTlsOid), new Asn1Tag(TagClass.ContextSpecific, 0));
            }
        }

        await SendAsync(writer, ct).ConfigureAwait(false);
        var (op, reader) = await ReceiveAsync(id, ct).ConfigureAwait(false);
        if (op != ExtendedResponseTag || ReadResultCode(reader) != LdapResultCodes.Success)
        {
            throw new LdapTransportException("The server refused StartTLS.");
        }

        _stream = await authenticate(_stream).ConfigureAwait(false);
    }

    public async Task<int> BindAsync(string dn, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dn);
        ArgumentException.ThrowIfNullOrEmpty(password);
        var id = NextId();
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(BindRequestTag))
            {
                writer.WriteInteger(3);
                writer.WriteOctetString(Encoding.UTF8.GetBytes(dn));
                writer.WriteOctetString(Encoding.UTF8.GetBytes(password), new Asn1Tag(TagClass.ContextSpecific, 0));
            }
        }

        using var timeout = Timeout(ct);
        await SendAsync(writer, timeout.Token).ConfigureAwait(false);
        var (op, reader) = await ReceiveAsync(id, timeout.Token).ConfigureAwait(false);
        if (op != BindResponseTag)
        {
            throw new LdapTransportException("Unexpected bind response.");
        }

        return ReadResultCode(reader);
    }

    public async Task<LdapSearchResult> SearchAsync(string baseDn, LdapScope scope, string filter, IReadOnlyList<string> attributes, int sizeLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(baseDn);
        ArgumentNullException.ThrowIfNull(attributes);
        var parsed = LdapFilter.Parse(filter);
        var id = NextId();
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(SearchRequestTag))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(baseDn));
                writer.WriteEnumeratedValue(scope);
                writer.WriteEnumeratedValue(DerefAliases.Never);
                writer.WriteInteger(sizeLimit);
                writer.WriteInteger((int)OperationTimeout.TotalSeconds);
                writer.WriteBoolean(false);
                parsed.Encode(writer);
                using (writer.PushSequence())
                {
                    foreach (var attribute in attributes)
                    {
                        writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute));
                    }
                }
            }
        }

        using var timeout = Timeout(ct);
        await SendAsync(writer, timeout.Token).ConfigureAwait(false);
        var entries = new List<LdapEntry>();
        while (true)
        {
            var (op, reader) = await ReceiveAsync(id, timeout.Token).ConfigureAwait(false);
            if (op == SearchEntryTag)
            {
                if (entries.Count >= Math.Max(sizeLimit, 1))
                {
                    throw new LdapTransportException("The server returned more entries than asked.");
                }

                entries.Add(ReadEntry(reader));
            }
            else if (op == SearchDoneTag)
            {
                return new LdapSearchResult(ReadResultCode(reader), entries);
            }
            else if (op != SearchReferenceTag)
            {
                throw new LdapTransportException("Unexpected search response.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence())
            {
                writer.WriteInteger(NextId());
                writer.WriteNull(UnbindRequestTag);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendAsync(writer, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or LdapTransportException or SocketException)
        {
            // The unbind is a courtesy.
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }

    private enum DerefAliases
    {
        Never = 0,
    }

    private int NextId() => Interlocked.Increment(ref _messageId);

    private static CancellationTokenSource Timeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(OperationTimeout);
        return cts;
    }

    private async Task SendAsync(AsnWriter writer, CancellationToken ct)
    {
        try
        {
            await _stream.WriteAsync(writer.Encode(), ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new LdapTransportException("Write to the directory server failed.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new LdapTransportException("The directory server did not answer in time.", ex);
        }
    }

    // Reads the next LDAPMessage for this request; notices of disconnection (message id 0) end the connection.
    private async Task<(Asn1Tag Op, AsnReader Reader)> ReceiveAsync(int expectedId, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var frame = await ReadFrameAsync(ct).ConfigureAwait(false);
                var message = new AsnReader(frame, AsnEncodingRules.BER).ReadSequence();
                if (!message.TryReadInt32(out var id))
                {
                    throw new LdapTransportException("Invalid message id.");
                }

                var op = message.PeekTag();
                if (id == 0)
                {
                    throw new LdapTransportException("The server closed the connection.");
                }

                if (id != expectedId)
                {
                    continue;
                }

                return (op, op.IsConstructed ? message.ReadSequence(op) : message);
            }
        }
        catch (AsnContentException ex)
        {
            throw new LdapTransportException("Malformed response from the directory server.", ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new LdapTransportException("Read from the directory server failed.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new LdapTransportException("The directory server did not answer in time.", ex);
        }
    }

    private async Task<byte[]> ReadFrameAsync(CancellationToken ct)
    {
        var header = new byte[6];
        await _stream.ReadExactlyAsync(header.AsMemory(0, 2), ct).ConfigureAwait(false);
        if (header[0] != 0x30)
        {
            throw new LdapTransportException("Not an LDAP message.");
        }

        int length;
        var headerLength = 2;
        if ((header[1] & 0x80) == 0)
        {
            length = header[1];
        }
        else
        {
            var count = header[1] & 0x7f;
            if (count is 0 or > 4)
            {
                // Indefinite lengths are not allowed in LDAP (RFC 4511 §5.1).
                throw new LdapTransportException("Invalid message length.");
            }

            await _stream.ReadExactlyAsync(header.AsMemory(2, count), ct).ConfigureAwait(false);
            long value = 0;
            for (var i = 0; i < count; i++)
            {
                value = (value << 8) | header[2 + i];
            }

            if (value > MaxMessageSize)
            {
                throw new LdapTransportException("Message too large.");
            }

            length = (int)value;
            headerLength += count;
        }

        var frame = new byte[headerLength + length];
        header.AsSpan(0, headerLength).CopyTo(frame);
        await _stream.ReadExactlyAsync(frame.AsMemory(headerLength, length), ct).ConfigureAwait(false);
        return frame;
    }

    private static int ReadResultCode(AsnReader op)
    {
        var code = op.ReadEnumeratedBytes();
        return code.Length is > 0 and <= 4 ? (int)new System.Numerics.BigInteger(code.Span, isUnsigned: false, isBigEndian: true) : -1;
    }

    private static LdapEntry ReadEntry(AsnReader op)
    {
        var dn = Encoding.UTF8.GetString(op.ReadOctetString());
        var attributes = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase);
        var list = op.ReadSequence();
        while (list.HasData)
        {
            var attribute = list.ReadSequence();
            var type = Encoding.UTF8.GetString(attribute.ReadOctetString());
            var values = new List<byte[]>();
            var set = attribute.ReadSetOf(skipSortOrderValidation: true);
            while (set.HasData)
            {
                values.Add(set.ReadOctetString());
            }

            attributes[type] = values;
        }

        return new LdapEntry(dn, attributes);
    }
}
