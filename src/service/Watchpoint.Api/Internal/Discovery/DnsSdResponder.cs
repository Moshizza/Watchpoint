using System.Globalization;
using System.Net;
using System.Text;
using Makaretu.Dns;

namespace Watchpoint.Api.Internal.Discovery;

/// <summary>What the node advertises (spec DSK §10): its instance and host names, main port, TXT data and addresses.</summary>
/// <param name="NodeName">The node name (instance label of the service).</param>
/// <param name="HostName">The host label, published as <c>&lt;label&gt;.local</c>.</param>
/// <param name="Port">The main HTTP(S) port.</param>
/// <param name="Tls">Whether the main port is HTTPS.</param>
/// <param name="SiteName">The site name (TXT <c>site</c>), absent before the site exists.</param>
/// <param name="ApiVersion">The API version (TXT <c>v</c>).</param>
/// <param name="Addresses">The node's IPv4 and IPv6 unicast addresses.</param>
internal sealed record DnsSdAdvert(
    string NodeName,
    string HostName,
    int Port,
    bool Tls,
    string? SiteName,
    string ApiVersion,
    IReadOnlyList<IPAddress> Addresses);

/// <summary>
/// The DNS-SD answers of a node (RFC 6763 over RFC 6762 multicast DNS, spec DSK §10): service type
/// <c>_watchpoint._tcp.local</c>, one instance named after the node, SRV to <c>&lt;host&gt;.local</c> on the main port,
/// TXT <c>site</c>, <c>node</c>, <c>v</c> (and <c>tls=0</c> on a plain HTTP node), A/AAAA for the host. Pure message
/// logic; <see cref="DnsSdAdvertiser"/> runs the sockets.
/// </summary>
internal sealed class DnsSdResponder(Func<DnsSdAdvert> advert)
{
    /// <summary>The DNS-SD service type.</summary>
    public static readonly DomainName ServiceType = new("_watchpoint._tcp.local");

    /// <summary>Service type enumeration (RFC 6763 §9).</summary>
    public static readonly DomainName ServiceEnumeration = new("_services._dns-sd._udp.local");

    /// <summary>TTL of host records (A/AAAA, SRV), RFC 6762 §10.</summary>
    public static readonly TimeSpan HostTtl = TimeSpan.FromSeconds(120);

    /// <summary>TTL of other records (PTR, TXT), RFC 6762 §10.</summary>
    public static readonly TimeSpan OtherTtl = TimeSpan.FromMinutes(75);

    /// <summary>The service instance name, <c>&lt;node&gt;._watchpoint._tcp.local</c>.</summary>
    public static DomainName InstanceName(DnsSdAdvert advert) =>
        new([Label(advert.NodeName), "_watchpoint", "_tcp", "local"]);

    /// <summary>The host name, <c>&lt;host&gt;.local</c>.</summary>
    public static DomainName HostName(DnsSdAdvert advert) => new([HostLabel(advert.HostName), "local"]);

    /// <summary>An unsolicited announcement (RFC 6762 §8.3); a TTL of zero says goodbye (§10.1).</summary>
    /// <param name="goodbye">Whether this is the goodbye before stopping.</param>
    /// <returns>The response message.</returns>
    public Message Announcement(bool goodbye = false)
    {
        var current = advert();
        var message = new Message { QR = true, AA = true };
        message.Answers.AddRange(ServiceRecords(current));
        message.Answers.AddRange(AddressRecords(current));
        if (goodbye)
        {
            foreach (var record in message.Answers)
            {
                record.TTL = TimeSpan.Zero;
            }
        }

        return message;
    }

    /// <summary>The response to a query, or <see langword="null"/> when it asks nothing this node answers.</summary>
    /// <param name="query">The received query.</param>
    /// <returns>The response.</returns>
    public Message? Answer(Message query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.QR || query.Questions.Count == 0)
        {
            return null;
        }

        var current = advert();
        var instance = InstanceName(current);
        var host = HostName(current);
        var response = new Message { QR = true, AA = true };
        foreach (var question in query.Questions)
        {
            var any = question.Type == DnsType.ANY;
            if (question.Name == ServiceEnumeration && (any || question.Type == DnsType.PTR))
            {
                response.Answers.Add(new PTRRecord { Name = ServiceEnumeration, DomainName = ServiceType, TTL = OtherTtl });
            }
            else if (question.Name == ServiceType && (any || question.Type == DnsType.PTR))
            {
                response.Answers.Add(Pointer(current));
                response.AdditionalRecords.AddRange(InstanceRecords(current));
                response.AdditionalRecords.AddRange(AddressRecords(current));
            }
            else if (question.Name == instance && (any || question.Type is DnsType.SRV or DnsType.TXT))
            {
                response.Answers.AddRange(InstanceRecords(current).Where(r => any || r.Type == question.Type));
                response.AdditionalRecords.AddRange(AddressRecords(current));
            }
            else if (question.Name == host && (any || question.Type is DnsType.A or DnsType.AAAA))
            {
                response.Answers.AddRange(AddressRecords(current).Where(r => any || r.Type == question.Type));
            }
        }

        return response.Answers.Count == 0 ? null : response;
    }

    /// <summary>The TXT strings: <c>site</c>, <c>node</c>, <c>v</c>, and <c>tls=0</c> for a plain HTTP node.</summary>
    /// <param name="advert">The advert.</param>
    /// <returns>The <c>key=value</c> strings.</returns>
    public static List<string> TxtStrings(DnsSdAdvert advert)
    {
        ArgumentNullException.ThrowIfNull(advert);
        var strings = new List<string>();
        if (!string.IsNullOrWhiteSpace(advert.SiteName))
        {
            strings.Add(Txt("site", advert.SiteName));
        }

        strings.Add(Txt("node", advert.NodeName));
        strings.Add(Txt("v", advert.ApiVersion));
        if (!advert.Tls)
        {
            strings.Add("tls=0");
        }

        return strings;
    }

    private static IEnumerable<ResourceRecord> ServiceRecords(DnsSdAdvert advert) =>
        [Pointer(advert), .. InstanceRecords(advert)];

    private static PTRRecord Pointer(DnsSdAdvert advert) =>
        new() { Name = ServiceType, DomainName = InstanceName(advert), TTL = OtherTtl };

    private static IEnumerable<ResourceRecord> InstanceRecords(DnsSdAdvert advert)
    {
        var instance = InstanceName(advert);
        yield return new SRVRecord { Name = instance, Target = HostName(advert), Port = (ushort)advert.Port, TTL = HostTtl };
        yield return new TXTRecord { Name = instance, Strings = TxtStrings(advert), TTL = OtherTtl };
    }

    private static IEnumerable<ResourceRecord> AddressRecords(DnsSdAdvert advert)
    {
        var host = HostName(advert);
        foreach (var address in advert.Addresses)
        {
            yield return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? new AAAARecord { Name = host, Address = address, TTL = HostTtl }
                : new ARecord { Name = host, Address = address, TTL = HostTtl };
        }
    }

    /// <summary>A TXT string, cut to the 255-byte limit of one string (RFC 6763 §6.1).</summary>
    private static string Txt(string key, string value)
    {
        var text = $"{key}={value}";
        while (Encoding.UTF8.GetByteCount(text) > 255)
        {
            text = text[..^1];
        }

        return text;
    }

    /// <summary>An instance label: any UTF-8 but dots, at most 63 bytes (RFC 6763 §4.3).</summary>
    private static string Label(string name)
    {
        var label = string.IsNullOrWhiteSpace(name) ? "watchpoint" : name.Replace('.', '-').Trim();
        while (Encoding.UTF8.GetByteCount(label) > 63)
        {
            label = label[..^1];
        }

        return label;
    }

    /// <summary>A host label: letters, digits and hyphens, lower case, at most 63 characters.</summary>
    private static string HostLabel(string name)
    {
        var builder = new StringBuilder();
        foreach (var c in name.ToLower(CultureInfo.InvariantCulture))
        {
            builder.Append(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? c : '-');
        }

        var label = builder.ToString().Trim('-');
        return label.Length == 0 ? "watchpoint" : label[..Math.Min(label.Length, 63)];
    }
}
