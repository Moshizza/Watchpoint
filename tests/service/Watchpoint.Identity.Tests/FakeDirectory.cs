using System.Collections.Concurrent;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Tests;

/// <summary>An in-memory LDAP directory: entries, passwords, and a filter evaluator over the parsed RFC 4515 filter.</summary>
internal sealed class FakeDirectory
{
    private readonly ConcurrentDictionary<string, (string Dn, Dictionary<string, List<byte[]>> Attributes)> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _passwords = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Operations { get; } = new();

    public FakeDirectory AddEntry(string dn, string? password, params (string Attribute, string Value)[] attributes)
    {
        var map = new Dictionary<string, List<byte[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (attribute, value) in attributes)
        {
            Add(map, attribute, Encoding.UTF8.GetBytes(value));
        }

        _entries[LdapEscaping.NormalizeDn(dn)] = (dn, map);
        if (password is not null)
        {
            _passwords[LdapEscaping.NormalizeDn(dn)] = password;
        }

        return this;
    }

    public FakeDirectory SetBinary(string dn, string attribute, byte[] value)
    {
        Add(_entries[LdapEscaping.NormalizeDn(dn)].Attributes, attribute, value);
        return this;
    }

    public FakeDirectory Set(string dn, string attribute, string value)
    {
        var attributes = _entries[LdapEscaping.NormalizeDn(dn)].Attributes;
        attributes[attribute] = [Encoding.UTF8.GetBytes(value)];
        return this;
    }

    public FakeDirectory Unset(string dn, string attribute)
    {
        _entries[LdapEscaping.NormalizeDn(dn)].Attributes.Remove(attribute);
        return this;
    }

    public void Remove(string dn) => _entries.TryRemove(LdapEscaping.NormalizeDn(dn), out _);

    public FakeDirectory AddUser(string uid, string password, string displayName, string? mail = null, Guid? guid = null, string ou = "ou=people,dc=corp,dc=local")
    {
        var dn = $"uid={uid},{ou}";
        AddEntry(dn, password, ("objectClass", "person"), ("uid", uid), ("displayName", displayName));
        if (mail is not null)
        {
            Set(dn, "mail", mail);
        }

        if (guid is { } g)
        {
            SetBinary(dn, "objectGUID", g.ToByteArray());
        }

        return this;
    }

    public FakeDirectory AddGroup(string cn, params string[] memberDns)
    {
        var dn = $"cn={cn},ou=groups,dc=corp,dc=local";
        AddEntry(dn, null, ("objectClass", "group"), ("cn", cn));
        foreach (var member in memberDns)
        {
            Add(_entries[LdapEscaping.NormalizeDn(dn)].Attributes, "member", Encoding.UTF8.GetBytes(member));
            if (_entries.TryGetValue(LdapEscaping.NormalizeDn(member), out var m))
            {
                Add(m.Attributes, "memberOf", Encoding.UTF8.GetBytes(dn));
            }
        }

        return this;
    }

    public int Bind(string dn, string password)
    {
        Operations.Enqueue("bind:" + dn);
        return _passwords.TryGetValue(LdapEscaping.NormalizeDn(dn), out var expected) && expected == password ? 0 : 49;
    }

    public LdapSearchResult Search(string baseDn, string filter, IReadOnlyList<string> attributes, int sizeLimit)
    {
        Operations.Enqueue("search:" + filter);
        var parsed = LdapFilter.Parse(filter);
        var suffix = LdapEscaping.NormalizeDn(baseDn);
        if (!_entries.ContainsKey(suffix) && !_entries.Keys.Any(k => k.EndsWith("," + suffix, StringComparison.Ordinal)))
        {
            return new LdapSearchResult(32, []);
        }

        var found = _entries.Where(e => e.Key == suffix || e.Key.EndsWith("," + suffix, StringComparison.Ordinal))
            .Where(e => Matches(parsed, e.Key, e.Value.Attributes))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => new LdapEntry(e.Value.Dn, e.Value.Attributes
                .Where(a => attributes.Contains(a.Key.Split(';')[0], StringComparer.OrdinalIgnoreCase))
                .ToDictionary(a => a.Key, a => (IReadOnlyList<byte[]>)a.Value, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        return found.Count > sizeLimit ? new LdapSearchResult(4, found.Take(sizeLimit).ToList()) : new LdapSearchResult(0, found);
    }

    private bool Matches(LdapFilter filter, string dn, Dictionary<string, List<byte[]>> attributes) => filter switch
    {
        LdapFilter.And and => and.Filters.All(f => Matches(f, dn, attributes)),
        LdapFilter.Or or => or.Filters.Any(f => Matches(f, dn, attributes)),
        LdapFilter.Not not => !Matches(not.Filter, dn, attributes),
        LdapFilter.Present p => attributes.ContainsKey(p.Attribute),
        LdapFilter.Compare { Tag: 3 } c => Values(attributes, c.Attribute).Any(v => string.Equals(v, Encoding.UTF8.GetString(c.Value), StringComparison.OrdinalIgnoreCase) ||
            (c.Attribute.Equals("member", StringComparison.OrdinalIgnoreCase) && LdapEscaping.NormalizeDn(v) == LdapEscaping.NormalizeDn(Encoding.UTF8.GetString(c.Value)))),
        LdapFilter.Substrings s => Values(attributes, s.Attribute).Any(v =>
            (s.Initial is null || v.StartsWith(Encoding.UTF8.GetString(s.Initial), StringComparison.OrdinalIgnoreCase)) &&
            (s.Final is null || v.EndsWith(Encoding.UTF8.GetString(s.Final), StringComparison.OrdinalIgnoreCase))),
        LdapFilter.Extensible { MatchingRule: LdapAuthenticator.NestedMembershipRule, Attribute: "member" } e =>
            IsNestedMember(LdapEscaping.NormalizeDn(Encoding.UTF8.GetString(e.Value)), dn, []),
        _ => false,
    };

    // Whether member (a user DN) is in group (a DN), directly or through groups.
    private bool IsNestedMember(string member, string group, HashSet<string> seen)
    {
        if (!seen.Add(group) || !_entries.TryGetValue(group, out var entry))
        {
            return false;
        }

        var members = Values(entry.Attributes, "member").Select(LdapEscaping.NormalizeDn).ToList();
        return members.Contains(member) || members.Any(m => IsNestedMember(member, m, seen));
    }

    private static IEnumerable<string> Values(Dictionary<string, List<byte[]>> attributes, string attribute) =>
        attributes.TryGetValue(attribute, out var values) ? values.Select(v => Encoding.UTF8.GetString(v)) : [];

    private static void Add(Dictionary<string, List<byte[]>> map, string attribute, byte[] value)
    {
        if (!map.TryGetValue(attribute, out var list))
        {
            map[attribute] = list = [];
        }

        list.Add(value);
    }
}

/// <summary>Fake connector: servers by URI, each up (a <see cref="FakeDirectory"/>) or down.</summary>
internal sealed class FakeLdapConnector : ILdapConnector
{
    public Dictionary<string, FakeDirectory?> Servers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Connections { get; } = [];

    public Task<ILdapConnection> ConnectAsync(Uri server, LdapProviderSettings settings, CancellationToken ct)
    {
        var key = server.GetLeftPart(UriPartial.Authority);
        lock (Connections)
        {
            Connections.Add(key);
        }

        if (!Servers.TryGetValue(key, out var directory) || directory is null)
        {
            throw new LdapTransportException("Connection refused (fake).");
        }

        return Task.FromResult<ILdapConnection>(new Connection(directory));
    }

    private sealed class Connection(FakeDirectory directory) : ILdapConnection
    {
        public Task<int> BindAsync(string dn, string password, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(password);
            return Task.FromResult(directory.Bind(dn, password));
        }

        public Task<LdapSearchResult> SearchAsync(string baseDn, LdapScope scope, string filter, IReadOnlyList<string> attributes, int sizeLimit, CancellationToken ct) =>
            Task.FromResult(directory.Search(baseDn, filter, attributes, sizeLimit));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Records the mapping requests (stands for RGT).</summary>
internal sealed class RecordingMappingTarget : IDirectoryMappingTarget
{
    public ConcurrentQueue<DirectoryMappingRequest> Requests { get; } = new();

    public Task<Result> ApplyAsync(DirectoryMappingRequest request, CancellationToken ct)
    {
        Requests.Enqueue(request);
        return Task.FromResult(Result.Success());
    }
}

/// <summary>
/// A minimal LDAPv3 server over TCP (bind, search, unbind, StartTLS) in front of a <see cref="FakeDirectory"/>, to run
/// the real wire client: plain, LDAPS or StartTLS with the given certificate.
/// </summary>
internal sealed class TestLdapServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly FakeDirectory _directory;
    private readonly X509Certificate2? _certificate;
    private readonly bool _ldaps;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public TestLdapServer(FakeDirectory directory, X509Certificate2? certificate = null, bool ldaps = false)
    {
        _directory = directory;
        _certificate = certificate;
        _ldaps = ldaps;
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            Stream stream = client.GetStream();
            try
            {
                if (_ldaps)
                {
                    stream = await UpgradeAsync(stream);
                }

                while (true)
                {
                    var frame = await ReadFrameAsync(stream);
                    var message = new AsnReader(frame, AsnEncodingRules.BER).ReadSequence();
                    message.TryReadInt32(out var id);
                    var tag = message.PeekTag();
                    if (tag.TagClass != TagClass.Application || tag.TagValue == 2)
                    {
                        return;
                    }

                    if (tag.TagValue == 0)
                    {
                        var op = message.ReadSequence(tag);
                        op.TryReadInt32(out _);
                        var dn = Encoding.UTF8.GetString(op.ReadOctetString());
                        var password = Encoding.UTF8.GetString(op.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
                        await WriteResultAsync(stream, id, 1, password.Length == 0 ? 53 : _directory.Bind(dn, password));
                    }
                    else if (tag.TagValue == 3)
                    {
                        var op = message.ReadSequence(tag);
                        var baseDn = Encoding.UTF8.GetString(op.ReadOctetString());
                        op.ReadEnumeratedBytes();
                        op.ReadEnumeratedBytes();
                        op.TryReadInt32(out var sizeLimit);
                        op.TryReadInt32(out _);
                        op.ReadBoolean();
                        var filter = Decode(op);
                        var attributes = new List<string>();
                        var list = op.ReadSequence();
                        while (list.HasData)
                        {
                            attributes.Add(Encoding.UTF8.GetString(list.ReadOctetString()));
                        }

                        var result = _directory.Search(baseDn, filter, attributes, sizeLimit == 0 ? int.MaxValue : sizeLimit);
                        foreach (var entry in result.Entries)
                        {
                            await WriteEntryAsync(stream, id, entry);
                        }

                        await WriteResultAsync(stream, id, 5, result.ResultCode);
                    }
                    else if (tag.TagValue == 23)
                    {
                        await WriteResultAsync(stream, id, 24, _certificate is null ? 2 : 0);
                        if (_certificate is not null)
                        {
                            stream = await UpgradeAsync(stream);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or AsnContentException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
                // Client gone or refused our certificate.
            }
        }
    }

    private async Task<Stream> UpgradeAsync(Stream stream)
    {
        var ssl = new SslStream(stream);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate });
        return ssl;
    }

    // Turns the BER filter back into its string form (enough for the filters the authenticator sends).
    private static string Decode(AsnReader reader)
    {
        var tag = reader.PeekTag();
        switch (tag.TagValue)
        {
            case 0 or 1:
                var set = reader.ReadSequence(tag);
                var sb = new StringBuilder(tag.TagValue == 0 ? "(&" : "(|");
                while (set.HasData)
                {
                    sb.Append(Decode(set));
                }

                return sb.Append(')').ToString();
            case 2:
                var not = reader.ReadSequence(tag);
                return "(!" + Decode(not) + ")";
            case 3:
                var eq = reader.ReadSequence(tag);
                return "(" + Encoding.UTF8.GetString(eq.ReadOctetString()) + "=" + LdapEscaping.EscapeFilterValue(Encoding.UTF8.GetString(eq.ReadOctetString())) + ")";
            case 7:
                return "(" + Encoding.UTF8.GetString(reader.ReadOctetString(tag)) + "=*)";
            case 9:
                var ext = reader.ReadSequence(tag);
                string? rule = null, type = null;
                if (ext.PeekTag().TagValue == 1)
                {
                    rule = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 1)));
                }

                if (ext.PeekTag().TagValue == 2)
                {
                    type = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 2)));
                }

                var value = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 3)));
                return "(" + type + (rule is null ? "" : ":" + rule) + ":=" + LdapEscaping.EscapeFilterValue(value) + ")";
            default:
                throw new AsnContentException("Filter not supported by the test server.");
        }
    }

    private enum ResultCode
    {
        Success = 0,
    }

    private static async Task WriteResultAsync(Stream stream, int id, int op, int code)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, op, true)))
            {
                writer.WriteEnumeratedValue((ResultCode)code);
                writer.WriteOctetString([]);
                writer.WriteOctetString([]);
            }
        }

        await stream.WriteAsync(writer.Encode());
    }

    private static async Task WriteEntryAsync(Stream stream, int id, LdapEntry entry)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, 4, true)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(entry.Dn));
                using (writer.PushSequence())
                {
                    foreach (var (name, values) in entry.Attributes)
                    {
                        using (writer.PushSequence())
                        {
                            writer.WriteOctetString(Encoding.UTF8.GetBytes(name));
                            using (writer.PushSetOf())
                            {
                                foreach (var value in values)
                                {
                                    writer.WriteOctetString(value);
                                }
                            }
                        }
                    }
                }
            }
        }

        await stream.WriteAsync(writer.Encode());
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header);
        int length = header[1];
        var lengthBytes = Array.Empty<byte>();
        if ((length & 0x80) != 0)
        {
            lengthBytes = new byte[length & 0x7f];
            await stream.ReadExactlyAsync(lengthBytes);
            length = 0;
            foreach (var b in lengthBytes)
            {
                length = (length << 8) | b;
            }
        }

        var frame = new byte[2 + lengthBytes.Length + length];
        header.CopyTo(frame, 0);
        lengthBytes.CopyTo(frame, 2);
        await stream.ReadExactlyAsync(frame.AsMemory(2 + lengthBytes.Length));
        return frame;
    }
}
