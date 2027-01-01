using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>A subscription at a camera.</summary>
/// <param name="Address">Where it is asked.</param>
/// <param name="References">What the camera wants to see again in the header of each request.</param>
/// <param name="Lasts">How long it lasts from now.</param>
internal sealed record EventSubscription(Uri Address, IReadOnlyList<XElement> References, TimeSpan Lasts);

/// <summary>What happened, as the camera says it.</summary>
/// <param name="Topic">The topic without the prefixes of its parts, e.g. <c>VideoSource/MotionAlarm</c>.</param>
/// <param name="Source">Which one of several, for people: the rule (motion area) that saw it, else the input or the picture.</param>
/// <param name="Origin">The same with everything the camera says of it: two rules of two pictures can have one name.</param>
/// <param name="Value">The state, when it is one of two.</param>
/// <param name="At">When, by the clock of the camera.</param>
internal sealed record CameraMessage(string Topic, string? Source, string Origin, bool? Value, DateTimeOffset? At);

/// <summary>The events of a camera (ONVIF Core, real-time pull-point notification).</summary>
internal sealed class EventsService(OnvifClient client, CameraAddress address, Uri service)
{
    /// <summary>How long a subscription is asked for. One that was left behind ends by then.</summary>
    public static readonly TimeSpan Term = TimeSpan.FromMinutes(5);

    /// <summary>How many messages are taken from one answer.</summary>
    public const int MaxMessages = 100;

    private const string Events = "http://www.onvif.org/ver10/events/wsdl";
    private const string Manager = "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/";
    private const int MaxTopics = 256;
    private const int MaxSources = 8;
    private const int MaxReferences = 8;
    private const int MaxReferenceLength = 2048;
    private static readonly XNamespace _tev = Events;
    private static readonly XNamespace _wsnt = "http://docs.oasis-open.org/wsn/b-2";
    private static readonly XNamespace _wsa = "http://www.w3.org/2005/08/addressing";

    /// <summary>Subscribes to everything the camera tells.</summary>
    /// <exception cref="CameraException">There is no subscription.</exception>
    public async ValueTask<EventSubscription> SubscribeAsync(CancellationToken ct)
    {
        var answer = (await CallAsync(service, [], Events + "/EventPortType/CreatePullPointSubscriptionRequest",
            new XElement(_tev + "CreatePullPointSubscription", new XElement(_tev + "InitialTerminationTime", XmlConvert.ToString(Term))), null, ct).ConfigureAwait(false))
            .First("CreatePullPointSubscriptionResponse");
        var reference = answer.Child("SubscriptionReference");
        var references = (reference.Child("ReferenceParameters")?.Elements() ?? []).Take(MaxReferences + 1).ToList();
        if (address.Service(reference.Child("Address").Text(2048)) is not { } at || references.Count > MaxReferences
            || references.Sum(r => r.ToString(SaveOptions.DisableFormatting).Length) > MaxReferenceLength)
        {
            throw new CameraException(CameraFailure.BadAnswer, "subscription");
        }

        references.ForEach(r => r.SetAttributeValue(_wsa + "IsReferenceParameter", true));
        return new EventSubscription(at, references, Lasts(answer));
    }

    /// <summary>Waits for messages; the answer is empty when there was none for <paramref name="wait"/>.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="wait">How long the camera waits for the first one.</param>
    /// <param name="patience">How much longer the answer may take.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="CameraException">The subscription is gone, or the camera.</exception>
    public async ValueTask<IReadOnlyList<CameraMessage>> PullAsync(EventSubscription subscription, TimeSpan wait, TimeSpan patience, CancellationToken ct)
    {
        var answer = (await CallAsync(subscription.Address, subscription.References, Events + "/PullPointSubscription/PullMessagesRequest",
            new XElement(_tev + "PullMessages", new XElement(_tev + "Timeout", XmlConvert.ToString(wait)), new XElement(_tev + "MessageLimit", MaxMessages)), wait + patience, ct)
            .ConfigureAwait(false)).First("PullMessagesResponse") ?? throw new CameraException(CameraFailure.BadAnswer, "messages");
        return [.. answer.Children("NotificationMessage").Take(MaxMessages).Select(Read).OfType<CameraMessage>()];
    }

    /// <summary>Makes a subscription last longer.</summary>
    /// <exception cref="CameraException">It does not.</exception>
    public async ValueTask<EventSubscription> RenewAsync(EventSubscription subscription, CancellationToken ct)
    {
        var answer = await CallAsync(subscription.Address, subscription.References, Manager + "RenewRequest",
            new XElement(_wsnt + "Renew", new XElement(_wsnt + "TerminationTime", XmlConvert.ToString(Term))), null, ct).ConfigureAwait(false);
        return subscription with { Lasts = Lasts(answer.First("RenewResponse")) };
    }

    /// <summary>Ends a subscription.</summary>
    /// <exception cref="CameraException">The camera did not take it.</exception>
    public async ValueTask UnsubscribeAsync(EventSubscription subscription, CancellationToken ct) =>
        await CallAsync(subscription.Address, subscription.References, Manager + "UnsubscribeRequest", new XElement(_wsnt + "Unsubscribe"), null, ct).ConfigureAwait(false);

    /// <summary>The topics the camera can send.</summary>
    /// <exception cref="CameraException">It does not say.</exception>
    public async ValueTask<IReadOnlyList<string>> GetTopicsAsync(CancellationToken ct)
    {
        var answer = await CallAsync(service, [], Events + "/EventPortType/GetEventPropertiesRequest", new XElement(_tev + "GetEventProperties"), null, ct).ConfigureAwait(false);
        return [.. Topics(answer.First("TopicSet"), string.Empty).Take(MaxTopics)];
    }

    /// <summary>A topic is an element with the attribute <c>topic</c>, in those of its parts.</summary>
    private static IEnumerable<string> Topics(XElement? set, string path)
    {
        foreach (var part in set?.Elements() ?? [])
        {
            var name = path + part.Name.LocalName;
            if (name.Length > 256)
            {
                continue;
            }

            if (part.Attributes().Any(a => a.Name.LocalName == "topic" && Bool(a.Value) == true))
            {
                yield return name;
            }

            foreach (var below in Topics(part, name + "/"))
            {
                yield return below;
            }
        }
    }

    private ValueTask<XElement> CallAsync(Uri to, IReadOnlyList<XElement> references, string action, XElement body, TimeSpan? wait, CancellationToken ct) =>
        client.CallAsync(to, action, body, SignIn.Person, ct, wait, open: false, [new XElement(_wsa + "Action", action), new XElement(_wsa + "To", to.AbsoluteUri), .. references]);

    /// <summary>How long it lasts: both times are of the camera, whatever its clock says.</summary>
    private static TimeSpan Lasts(XElement? answer)
    {
        var granted = Time(answer.Child("TerminationTime").Text()) - Time(answer.Child("CurrentTime").Text());
        return granted is not { } given || given > Term ? Term : given < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : given;
    }

    internal static CameraMessage? Read(XElement notification)
    {
        // tns1:VideoSource/MotionAlarm: the prefix is only a name for a namespace, which a camera may choose.
        if (notification.Child("Topic").Text(256) is not { } topic || notification.Child("Message").First("Message") is not { } message)
        {
            return null;
        }

        var parts = topic.Split('/').Select(p => p[(p.LastIndexOf(':') + 1)..]);
        var source = Items(message.Child("Source")).Take(MaxSources).ToList();
        return new CameraMessage(string.Join('/', parts), (source.FirstOrDefault(s => s.Name == "Rule" && s.Value is not null) is { Value: { } rule } ? rule : source.FirstOrDefault().Value),
            string.Join('\u001f', source.Select(s => s.Value)), Items(message.Child("Data")).Select(i => Bool(i.Value)).FirstOrDefault(v => v is not null), Time(message.Attribute("UtcTime")?.Value));
    }

    private static IEnumerable<(string? Name, string? Value)> Items(XElement? part) =>
        part.Children("SimpleItem").Select(i => (i.Attribute("Name")?.Value, KnownCameras.Text(i.Attribute("Value")?.Value)));

    private static bool? Bool(string? text) => text?.ToUpperInvariant() switch
    {
        "TRUE" or "1" => true,
        "FALSE" or "0" => false,
        _ => null,
    };

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;
}
