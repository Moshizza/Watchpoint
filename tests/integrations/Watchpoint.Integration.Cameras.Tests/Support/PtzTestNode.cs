using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>The PTZ node of the test camera: it turns with the speed it was told, until its time is over or somebody says stop.</summary>
internal sealed class PtzTestNode(TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly ConcurrentQueue<string> _done = new();
    private (double Speed, DateTimeOffset From, DateTimeOffset? Until) _move;
    private double _pan;

    /// <summary>Gets or sets the clock; the suite gives the one of the connector.</summary>
    public TimeProvider Clock { get; set; } = time;

    /// <summary>Gets or sets whether a move can have a limit.</summary>
    public bool KnowsTimeout { get; set; } = true;

    /// <summary>Gets or sets whether the camera can look at a part of the picture.</summary>
    public bool KnowsPicture { get; set; } = true;

    public bool KnowsHome { get; set; } = true;

    public bool KnowsZoom { get; set; } = true;

    /// <summary>Gets what the camera was told, in short words.</summary>
    public IReadOnlyList<string> Done => [.. _done];

    /// <summary>Gets where it looks.</summary>
    public double Pan
    {
        get
        {
            lock (_lock)
            {
                var now = Clock.GetUtcNow();
                return Math.Round(_pan + (_move.Speed * ((_move.Until is { } end && end < now ? end : now) - _move.From).TotalSeconds), 6);
            }
        }
    }

    public (bool Fault, string Text)? Answer(XElement body)
    {
        XElement? Part(string name) => body.Descendants().FirstOrDefault(e => e.Name.LocalName == name);
        string Vector(string name) => Part(name) is { } v ? $" {name}({string.Join(' ', v.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Value[(a.Value.LastIndexOf('/') + 1)..]))})" : "";
        switch (body.Name.LocalName)
        {
            case "GetNodes":
                return (false, $"{Node("node1", false, false, false)}{Node("node2", KnowsPicture, KnowsHome, KnowsZoom)}");
            case "GetPresets":
                return (false, "<z:Preset token=\"1\"><tt:Name>Door</tt:Name></z:Preset><z:Preset token=\"2\"/><z:Preset><tt:Name>none</tt:Name></z:Preset><z:Preset token=\"1\"><tt:Name>again</tt:Name></z:Preset>");
            case "GotoPreset" when Part("PresetToken")!.Value is not ("1" or "2"):
                return (true, "NoToken");
            case "ContinuousMove" when Part("Timeout") is not null && !KnowsTimeout:
                return (true, "TimeoutNotSupported");
            case "ContinuousMove":
                Move(double.Parse(Part("PanTilt")!.Attribute("x")!.Value, CultureInfo.InvariantCulture), Part("Timeout") is { } limit ? XmlConvert.ToTimeSpan(limit.Value) : null);
                break;
            case "Stop" or "RelativeMove" or "GotoHomePosition" or "GotoPreset":
                Move(0, null);
                break;
            default:
                return null;
        }

        _done.Enqueue($"{body.Name.LocalName} {Part("ProfileToken")!.Value}{Vector("PanTilt")}{Vector("Zoom")}{(Part("Timeout") ?? Part("PresetToken"))?.Value.Insert(0, " ")}");
        return (false, "");
    }

    private void Move(double speed, TimeSpan? limit)
    {
        var pan = Pan;
        lock (_lock)
        {
            var now = Clock.GetUtcNow();
            (_pan, _move) = (pan, (speed, now, now + limit));
        }
    }

    private static string Node(string token, bool picture, bool home, bool zoom)
    {
        string Space(string name, string uri) => $"<tt:{name}><tt:URI>http://www.onvif.org/ver10/tptz/{uri}</tt:URI></tt:{name}>";
        return $"<z:PTZNode token=\"{token}\"><tt:SupportedPTZSpaces>{Space("RelativePanTiltTranslationSpace", "PanTiltSpaces/TranslationGenericSpace")}"
            + (picture ? Space("RelativePanTiltTranslationSpace", "PanTiltSpaces/TranslationSpaceFov") + Space("RelativeZoomTranslationSpace", "ZoomSpaces/TranslationSpaceFov") : "")
            + Space("ContinuousPanTiltVelocitySpace", "PanTiltSpaces/VelocityGenericSpace") + (zoom ? Space("ContinuousZoomVelocitySpace", "ZoomSpaces/VelocityGenericSpace") : "")
            + $"</tt:SupportedPTZSpaces><tt:MaximumNumberOfPresets>16</tt:MaximumNumberOfPresets><tt:HomeSupported>{(home ? "true" : "false")}</tt:HomeSupported></z:PTZNode>";
    }
}
