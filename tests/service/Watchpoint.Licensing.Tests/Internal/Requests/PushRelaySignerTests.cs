using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Requests;

/// <summary>The signature under the requests to the push relay (spec PSH §3.2, §4.2).</summary>
public sealed class PushRelaySignerTests
{
    [Fact]
    public async Task PSH_U_043_Requests_to_the_relay_are_signed_with_the_key_of_the_installation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new ImportHarness();
        var vault = new FakeSecretVault();
        var signer = new PushRelaySigner(new InstallationKey(node.Database, vault, node.Audit), new InstallationIdProvider(ImportHarness.Site, "none"), node.Time);
        var body = Encoding.UTF8.GetBytes("""{"code":"x"}""");

        foreach (var (site, sender) in new[] { ((string?)null, ImportHarness.Site.ToString()), ("site-1", "site-1") })
        {
            var headers = (await signer.SignAsync("POST", "/v1/tokens", site, body, ct)).Value;
            headers[PushRelaySignature.SiteHeader].ShouldBe(sender);
            var at = long.Parse(headers[PushRelaySignature.TimeHeader], CultureInfo.InvariantCulture);
            at.ShouldBe(node.Time.GetUtcNow().ToUnixTimeMilliseconds());

            await using var db = node.Database.CreateDbContext();
            var key = Convert.FromBase64String((await db.InstallationKeys.SingleAsync(ct)).PublicKey);
            Signatures.Verify(PushRelaySignature.Content("POST", "/v1/tokens", sender, at, body), Convert.FromBase64String(headers[PushRelaySignature.SignatureHeader]), key).ShouldBeTrue();
        }

        vault.ReadFailure = "secrets.unavailable";
        (await signer.SignAsync("POST", "/v1/tokens", null, body, ct)).IsSuccess.ShouldBeFalse();
    }
}
