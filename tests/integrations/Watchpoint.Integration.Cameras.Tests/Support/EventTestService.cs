using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>The events of the test camera: subscriptions that end by its clock, and answers that wait until there is a message.</summary>
internal sealed class EventTestService(TimeProvider time, Func<string> host)
{
    private const string Tev = "http://www.onvif.org/ver10/events/wsdl";
    private const string Wsnt = "http://docs.oasis-open.org/wsn/b-2";
    private readonly ConcurrentDictionary<int, (DateTimeOffset Until, ConcurrentQueue<string> Messages, SemaphoreSlim Arrived)> _open = new();
    private int _last;

    public bool KnowsRenew { get; set; } = true;

    /// <summary>Gets or sets whether it answers at once although there is nothing.</summary>
    public bool Hasty { get; set; }

    public string ReportedPath { get; set; } = "/onvif/sub";

    /// <summary>Gets the messages a new subscription begins with: the states as they are.</summary>
    public ConcurrentQueue<string> Initial { get; } = new();

    public int Open => _open.Count(s => s.Value.Until > time.GetUtcNow());

    /// <summary>Starts anew: no subscription is known any more, and nobody waits.</summary>
    public void Forget()
    {
        var before = _open.Values.ToList();
        _open.Clear();
        before.ForEach(s => s.Arrived.Release());
    }

    public static string Message(string topic, string data, DateTimeOffset at, string? source = null, string operation = "Changed") =>
        $"<w:NotificationMessage xmlns:w=\"{Wsnt}\" xmlns:tns1=\"http://www.onvif.org/ver10/topics\"><w:Topic Dialect=\"d\">tns1:{topic}</w:Topic><w:Message><tt:Message UtcTime=\"{at.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\" PropertyOperation=\"{operation}\">"
        + $"<tt:Source>{(source is null ? "" : $"<tt:SimpleItem Name=\"Token\" Value=\"{source}\"/>")}</tt:Source><tt:Data>{data}</tt:Data></tt:Message></w:Message></w:NotificationMessage>";

    public static string State(bool value, string name = "State") => $"<tt:SimpleItem Name=\"{name}\" Value=\"{(value ? "true" : "false")}\"/>";

    public void Say(string topic, string data, string? source = null, TimeSpan clock = default)
    {
        foreach (var (_, messages, arrived) in _open.Values)
        {
            messages.Enqueue(Message(topic, data, time.GetUtcNow() + clock, source));
            arrived.Release();
        }
    }

    /// <summary>Answers, or gives <see langword="false"/> for what it does not know.</summary>
    public async Task<bool> AnswerAsync(HttpContext context, XElement envelope, XElement body)
    {
        string Times(DateTimeOffset until, string ns) => $"<{ns}:CurrentTime>{time.GetUtcNow():o}</{ns}:CurrentTime><{ns}:TerminationTime>{until:o}</{ns}:TerminationTime>";
        if (body.Name.LocalName == "CreatePullPointSubscription")
        {
            var (number, until) = (Interlocked.Increment(ref _last), Until(body));
            _open[number] = (until, new ConcurrentQueue<string>(Initial), new SemaphoreSlim(Initial.Count));
            await OnvifTestDevice.WriteAsync(context, $"<v:CreatePullPointSubscriptionResponse xmlns:v=\"{Tev}\" xmlns:w=\"{Wsnt}\" xmlns:a=\"http://www.w3.org/2005/08/addressing\"><v:SubscriptionReference><a:Address>{host()}{ReportedPath}</a:Address><a:ReferenceParameters><x:Number xmlns:x=\"urn:cam\">{number}</x:Number></a:ReferenceParameters></v:SubscriptionReference>{Times(until, "w")}</v:CreatePullPointSubscriptionResponse>");
            return true;
        }

        var id = int.Parse(envelope.Descendants(XName.Get("Number", "urn:cam")).FirstOrDefault()?.Value ?? "0", CultureInfo.InvariantCulture);
        if (body.Name.LocalName is not ("PullMessages" or "Renew" or "Unsubscribe"))
        {
            return false;
        }

        if (!_open.TryGetValue(id, out var subscription) || subscription.Until <= time.GetUtcNow())
        {
            await OnvifTestDevice.FaultAsync(context, "ResourceUnknownFault");
            return true;
        }

        switch (body.Name.LocalName)
        {
            case "Renew" when !KnowsRenew:
                return false;
            case "Renew":
                _open[id] = subscription with { Until = Until(body) };
                await OnvifTestDevice.WriteAsync(context, $"<w:RenewResponse xmlns:w=\"{Wsnt}\">{Times(Until(body), "w")}</w:RenewResponse>");
                return true;
            case "Unsubscribe":
                _open.TryRemove(id, out _);
                await OnvifTestDevice.WriteAsync(context, $"<w:UnsubscribeResponse xmlns:w=\"{Wsnt}\"/>");
                return true;
            default:
                var messages = new List<string>();
                if (!Hasty)
                {
                    using var limit = new CancellationTokenSource(XmlConvert.ToTimeSpan(body.Elements().Single(e => e.Name.LocalName == "Timeout").Value), time);
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, context.RequestAborted);
                    try
                    {
                        await subscription.Arrived.WaitAsync(both.Token);
                    }
                    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                    {
                        // Nothing happened.
                    }
                }

                while (subscription.Messages.TryDequeue(out var message))
                {
                    messages.Add(message);
                }

                await OnvifTestDevice.WriteAsync(context, $"<v:PullMessagesResponse xmlns:v=\"{Tev}\">{Times(subscription.Until, "v")}{string.Concat(messages)}</v:PullMessagesResponse>");
                return true;
        }
    }

    private DateTimeOffset Until(XElement body) =>
        time.GetUtcNow() + XmlConvert.ToTimeSpan(body.Elements().Single(e => e.Name.LocalName is "InitialTerminationTime" or "TerminationTime").Value);
}
