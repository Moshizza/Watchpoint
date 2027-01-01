using System.Net.Http.Headers;
using Shouldly;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

public sealed class AuthTests
{
    [Fact]
    public void RTSP_U_001_The_password_digest_is_that_of_the_ONVIF_programmers_guide() =>
        WsSecurity.Digest(Convert.FromBase64String("LKqI6G/AikKCQrN0zqZFlg=="), "2010-09-16T07:50:45Z", "userpassword").ShouldBe("tuOSpGlFlIXsozq4HFNeeGeFLEI=");

    [Theory]
    [InlineData("MD5", "8ca523f5e9506fed4657c9700eebdbec")]
    [InlineData("SHA-256", "753927fa0e85d155564e2e272a28d1802ca10daf4496794697cf8db5856cb6c1")]
    public void RTSP_U_021_A_digest_is_that_of_RFC_7616(string algorithm, string expected)
    {
        var challenge = DigestChallenge.Choose([new AuthenticationHeaderValue("Digest",
            $"realm=\"http-auth@example.org\", qop=\"auth, auth-int\", algorithm={algorithm}, nonce=\"7ypf/xlj9XXwfDPEoM4URrv/xwf94BcCAzFZH4GiTo0v\", opaque=\"FQhe/qaU925kfnzjCev0ciny7QMkPqMAFRtzCUYo5tdS\"")]);

        challenge!.Answer(new CameraCredentials("Mufasa", "Circle of Life"), "GET", "/dir/index.html", "f2/wE4q74E6zIJEtWaHKaf5wv/H5QzzpXusqGemxURZJ")
            .ShouldContain($"response=\"{expected}\"");
    }

    [Fact]
    public void RTSP_U_021_A_digest_without_qop_and_the_better_of_two_and_none_that_is_not_known()
    {
        AuthenticationHeaderValue Offer(string parts) => new("Digest", parts);
        DigestChallenge.Choose([Offer("realm=\"r\", nonce=\"n\"")])!.Answer(new CameraCredentials("u", "p"), "GET", "/").ShouldNotContain("qop");
        DigestChallenge.Choose([Offer("nonce=\"a\", algorithm=MD5"), Offer("nonce=\"b\", algorithm=SHA-256")])!
            .Answer(new CameraCredentials("u", "p"), "GET", "/").ShouldContain("nonce=\"b\"");
        DigestChallenge.Choose([Offer("nonce=\"a\", algorithm=SHA-512"), Offer("nonce=\"a\", qop=\"auth-int\""), Offer("realm=\"no nonce\""), Offer("=,=\",\"")]).ShouldBeNull();
    }

    [Fact]
    public void RTSP_U_022_After_a_refusal_the_password_is_tried_slower_and_slower()
    {
        var time = TestTime.CreateProvider();
        var guard = new AccessGuard(time);
        guard.MayTry().ShouldBeTrue();

        var waits = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            guard.Refused();
            guard.Closed.ShouldBeTrue();
            var minutes = 0;
            for (; !guard.MayTry(); minutes++)
            {
                time.Advance(TimeSpan.FromMinutes(1));
            }

            waits.Add(minutes);
        }

        waits.ShouldBe([2, 4, 8, 16, 32, 60, 60]);
        guard.Accepted();
        guard.Closed.ShouldBeFalse();
        guard.Refused();
        time.Advance(AccessGuard.First);
        guard.MayTry().ShouldBeTrue();
    }

    [Fact]
    public void RTSP_U_023_No_text_of_the_credentials_and_of_an_error_holds_what_is_secret()
    {
        new CameraCredentials("bob", "secret").ToString().ShouldBe(nameof(CameraCredentials));
        new CameraException(CameraFailure.Fault, "<b>rtsp://bob:secret@x\r\n" + new string('a', 200)).Message.Length.ShouldBeLessThan(80);
        new CameraException(CameraFailure.Fault, "ter:\r\n").Message.ShouldBe("Fault (ter)");
    }
}
