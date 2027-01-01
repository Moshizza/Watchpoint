using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>What a camera says of itself.</summary>
internal sealed record DeviceInformation(string? Manufacturer, string? Model, string? Firmware, string? Serial);

/// <summary>The services of a camera, at the addresses to use.</summary>
internal sealed record CameraServices(Uri? Media, Uri? Media2, Uri? Ptz, Uri? Events);

/// <summary>The device service (ONVIF Core): the clock, the services and the make of a camera.</summary>
internal sealed class DeviceService(OnvifClient client, CameraAddress address, SignIn signIn = SignIn.Person)
{
    private const string Namespace = "http://www.onvif.org/ver10/device/wsdl";
    private static readonly XNamespace _tds = Namespace;

    /// <summary>The clock of the camera, or <see langword="null"/> when it does not tell the time in a way that can be used.</summary>
    public async ValueTask<DateTimeOffset?> GetTimeAsync(CancellationToken ct)
    {
        var body = await CallAsync("GetSystemDateAndTime", SignIn.None, open: true, ct).ConfigureAwait(false);
        var utc = body.First("UTCDateTime");
        var (date, time) = (utc.Child("Date"), utc.Child("Time"));
        int?[] parts = [Whole(date.Child("Year")), Whole(date.Child("Month")), Whole(date.Child("Day")), Whole(time.Child("Hour")), Whole(time.Child("Minute")), Whole(time.Child("Second"))];
        if (parts.Any(p => p is null))
        {
            return null;
        }

        try
        {
            // A leap second is the 60th.
            return new DateTimeOffset(parts[0]!.Value, parts[1]!.Value, parts[2]!.Value, parts[3]!.Value, parts[4]!.Value, Math.Min(parts[5]!.Value, 59), TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <remarks>ONVIF lets every camera say these without a user (PRE_AUTH), so an answer says nothing about the password.</remarks>
    /// <summary>The services, asked for in the new way (GetServices) and, where the camera does not know it, in the old one.</summary>
    public async ValueTask<CameraServices> GetServicesAsync(CancellationToken ct)
    {
        try
        {
            var body = await CallAsync("GetServices", signIn, open: true, ct, new XElement(_tds + "IncludeCapability", false)).ConfigureAwait(false);
            var services = body.First("GetServicesResponse").Children("Service").Take(64)
                .Select(s => (Namespace: s.Child("Namespace").Text(256), Address: s.Child("XAddr").Text(2048))).ToList();
            string? Of(string ns) => services.FirstOrDefault(s => s.Namespace == ns).Address;
            if (services.Count > 0)
            {
                address.LearnOwn(Of(Namespace));
                return new CameraServices(address.Service(Of("http://www.onvif.org/ver10/media/wsdl")), address.Service(Of("http://www.onvif.org/ver20/media/wsdl")),
                    address.Service(Of("http://www.onvif.org/ver20/ptz/wsdl")), address.Service(Of("http://www.onvif.org/ver10/events/wsdl")));
            }
        }
        catch (CameraException ex) when (ex.Failure is CameraFailure.NotSupported or CameraFailure.Fault or CameraFailure.BadAnswer)
        {
            // Profile S cameras of the first years.
        }

        var capabilities = (await CallAsync("GetCapabilities", signIn, open: true, ct, new XElement(_tds + "Category", "All")).ConfigureAwait(false)).First("Capabilities");
        string? Old(string name) => capabilities.Child(name).Child("XAddr").Text(2048);
        address.LearnOwn(Old("Device"));
        return new CameraServices(address.Service(Old("Media")), null, address.Service(Old("PTZ")), address.Service(Old("Events")));
    }

    /// <summary>The make of the camera.</summary>
    public async ValueTask<DeviceInformation> GetInformationAsync(CancellationToken ct)
    {
        var info = (await CallAsync("GetDeviceInformation", signIn, open: false, ct).ConfigureAwait(false)).First("GetDeviceInformationResponse");
        return new DeviceInformation(info.Child("Manufacturer").Text(), info.Child("Model").Text(), info.Child("FirmwareVersion").Text(), info.Child("SerialNumber").Text());
    }

    private static int? Whole(XElement? element) => element.Number() is { } number && number == Math.Truncate(number) && Math.Abs(number) < 10_000 ? (int)number : null;

    private ValueTask<XElement> CallAsync(string name, SignIn who, bool open, CancellationToken ct, params object[] content) =>
        client.CallAsync(address.DeviceService, $"{Namespace}/{name}", new XElement(_tds + name, content), who, ct, open: open);
}
