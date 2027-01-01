using System.Net.Http.Headers;
using Shouldly;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

public sealed class AuthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task RTSP_U_022_After_a_refusal_the_password_is_tried_slower_and_slower()
    {
        var time = TestTime.CreateProvider();
        var guard = new AccessGuard(time);
        async Task RefuseAsync()
        {
            using var pass = await guard.EnterAsync(SignIn.Supervision, Ct);
            pass.Refused(CameraFailure.Refused);
        }

        var waits = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            await RefuseAsync();
            guard.Refusal!.Failure.ShouldBe(CameraFailure.Refused);
            var minutes = 0;
            for (; !guard.Due; minutes++)
            {
                time.Advance(TimeSpan.FromMinutes(1));
            }

            waits.Add(minutes);
        }

        waits.ShouldBe([2, 4, 8, 16, 32, 60, 60]);
        using (var pass = await guard.EnterAsync(SignIn.Supervision, Ct))
        {
            pass.Accepted();
        }

        guard.Refusal.ShouldBeNull();
        await RefuseAsync();
        guard.Refusal!.NextTry.ShouldBe(time.GetUtcNow() + AccessGuard.First);
    }

    [Fact]
    public async Task RTSP_U_022_Requests_that_were_under_way_together_are_one_refusal()
    {
        var time = TestTime.CreateProvider();
        var guard = new AccessGuard(time);
        using (var good = await guard.EnterAsync(SignIn.Person, Ct))
        {
            good.Accepted();
        }

        var passes = new List<AccessGuard.Pass>();
        for (var i = 0; i < 5; i++)
        {
            passes.Add(await guard.EnterAsync(SignIn.Person, Ct));
        }

        passes.Take(4).ToList().ForEach(p => p.Refused(CameraFailure.Refused));
        passes[4].Accepted();

        guard.Refusal!.NextTry.ShouldBe(time.GetUtcNow() + AccessGuard.First, "an answer to an older request does not open it either");
        passes.ForEach(p => p.Dispose());
    }

    [Fact]
    public void RTSP_U_023_No_text_of_the_credentials_and_of_an_error_holds_what_is_secret()
    {
        new CameraCredentials("bob", "secret").ToString().ShouldBe(nameof(CameraCredentials));
        new CameraException(CameraFailure.Fault, "<b>rtsp://bob:secret@x\r\n" + new string('a', 200)).Message.Length.ShouldBeLessThan(80);
        new CameraException(CameraFailure.Fault, "ter:\r\n").Message.ShouldBe("Fault (ter)");
    }
}
