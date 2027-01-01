using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>What the settings may say.</summary>
public sealed class CameraSettingsTests
{
    private static Result<CameraSettings> Parse(string json) => CameraSettingsParser.Parse(JsonDocument.Parse(json).RootElement);

    private static string Camera(string fields, string more = "\"allowInsecureHttp\":true") => $$"""{{{more}},"cameras":[{"id":"c1",{{fields}}}]}""";

    [Theory]
    [InlineData("\"address\":\"10.0.0.5\"", "http://10.0.0.5/onvif/device_service")]
    [InlineData("\"address\":\"cam.site\",\"port\":8080", "http://cam.site:8080/onvif/device_service")]
    [InlineData("\"address\":\"fd00::5\",\"https\":true", "https://[fd00::5]/onvif/device_service")]
    [InlineData("\"deviceServiceUrl\":\"https://cam:444/x\"", "https://cam:444/x")]
    public void RTSP_U_020_The_address_of_the_device_service(string fields, string expected)
    {
        var settings = Parse(Camera(fields)).Value;

        settings.Cameras.Single().DeviceService.ShouldBe(new Uri(expected));
        settings.Cameras.Single().Name.ShouldBe("c1");
        (settings.HealthInterval, settings.RequestTimeout, settings.MaxConcurrency).ShouldBe((TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), 64));
    }

    [Theory]
    [InlineData("\"mode\":\"onvif\"", "/cameras/0/address", "common.value.required")]
    [InlineData("\"mode\":\"rtsp\"", "/cameras/0/mainUrl", "common.value.required")]
    [InlineData("\"address\":\"http://cam\"", "/cameras/0/address", CameraSettingsParser.AddressInvalidCode)]
    [InlineData("\"address\":\"cam\",\"credentials\":\"none\"", "/cameras/0/credentials", CameraSettingsParser.CredentialsUnknownCode)]
    [InlineData("\"address\":\"cam\",\"pinSha256\":\"12\"", "/cameras/0/pinSha256", CameraSettingsParser.PinInvalidCode)]
    [InlineData("\"mode\":\"rtsp\",\"mainUrl\":\"http://cam/x\"", "/cameras/0/mainUrl", CameraSettingsParser.UrlInvalidCode)]
    [InlineData("\"mode\":\"rtsp\",\"mainUrl\":\"rtsp://cam/x#transport=tcp\"", "/cameras/0/mainUrl", CameraSettingsParser.UrlInvalidCode)]
    [InlineData("\"mode\":\"rtsp\",\"mainUrl\":\"rtsp://cam/{x}\"", "/cameras/0/mainUrl", CameraSettingsParser.UrlInvalidCode)]
    [InlineData("\"mode\":\"rtsp\",\"mainUrl\":\"rtsp://u:secret@cam/x\"", "/cameras/0/mainUrl", CameraSettingsParser.UrlCredentialsCode)]
    [InlineData("\"address\":\"cam\",\"port\":0", "/cameras/0/port", "common.value.out_of_range")]
    public void RTSP_U_020_What_is_wrong_is_said_at_its_place_and_not_repeated(string fields, string path, string code)
    {
        var error = Parse(Camera(fields)).Error;

        var field = error.FieldErrors.ShouldHaveSingleItem();
        (field.Path, field.Code.Value).ShouldBe((path, code));
        JsonSerializer.Serialize(field.Args).ShouldNotContain("secret");
    }

    [Fact]
    public void RTSP_U_020_HTTP_without_encryption_must_be_allowed()
    {
        var field = Parse(Camera("\"name\":\"Gate\",\"address\":\"cam\"", "\"maxConcurrency\":8")).Error.FieldErrors.ShouldHaveSingleItem();
        (field.Path, field.Code.Value, field.Args["camera"]).ShouldBe(("/cameras/0/https", CameraSettingsParser.HttpNotAllowedCode, "Gate"));
        Parse(Camera("\"address\":\"cam\",\"https\":true", "\"maxConcurrency\":8")).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void RTSP_U_020_Ids_are_used_once_and_an_authority_is_a_certificate()
    {
        var codes = Parse("""{"customCaPem":"no","credentialSets":[{"id":"a"},{"id":"a"}],"cameras":[{"id":"x","mode":"rtsp","mainUrl":"rtsp://h/1","credentials":"a"},{"id":"x","mode":"rtsp","mainUrl":"rtsp://h/2","credentials":"a"}]}""")
            .Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value);

        codes.ShouldBe(["/credentialSets/1/id common.value.duplicate", "/customCaPem " + CameraSettingsParser.CaInvalidCode, "/cameras/1/id common.value.duplicate"]);
    }

    [Fact]
    public async Task RTSP_U_027_What_is_known_of_2000_cameras_fits_into_the_store()
    {
        var store = new Testing.Fakes.TestConnectionStore(new Testing.Fakes.TestObservationSink());
        var longest = KnownCameras.Text(new string('\u0627', 500) + "\n")!;
        longest.Length.ShouldBe(32);
        var cameras = Enumerable.Range(0, CameraSettings.MaxCameras).Select(i => ($"camera-with-a-long-name-of-the-site-and-of-its-building-{i:0000}",
            new CameraFacts(longest, longest, longest, longest, "h264", true))).ToList();

        await new KnownCameras(store).SaveAsync(cameras, TestContext.Current.CancellationToken);

        var known = new KnownCameras(store);
        (await known.LoadAsync(TestContext.Current.CancellationToken)).Count.ShouldBe(CameraSettings.MaxCameras);
        var sizes = await Task.WhenAll(Enumerable.Range(0, 64).Select(async i => (await store.GetAsync($"cameras.{i:00}", CancellationToken.None))!.Length));
        sizes.Max().ShouldBeLessThan(64 * 1024);
        sizes.Sum().ShouldBeLessThan(1024 * 1024);

        await known.SaveAsync(cameras.Take(1), TestContext.Current.CancellationToken);
        (await new KnownCameras(store).LoadAsync(TestContext.Current.CancellationToken)).Keys.ShouldHaveSingleItem();
    }
}
