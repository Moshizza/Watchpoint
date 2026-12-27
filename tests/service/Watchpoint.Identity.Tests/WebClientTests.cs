using System.Net;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Tests;

/// <summary>The settings of the web client at sign-in and refresh (spec WEB §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "WEB")]
public sealed class WebClientTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private static readonly ChangeContext _ctx = new(null, "test");
    private readonly TestIdentityHarness _harness = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    private static ClientContext Web(string instance = "browser", string? from = "10.1.2.3") => new(ClientKind.Web, instance, RemoteIp: from is null ? null : IPAddress.Parse(from));

    private async Task<Result<SignInOutcome>> SignInAsync(ClientContext client, string password = Password) =>
        await _harness.CreateAuthService().SignInLocalAsync(new SignInRequest("op.one", password, client), Ct);

    private async Task<TokenPair> SignedAsync(ClientContext client) => ((SignInOutcome.Signed)(await SignInAsync(client)).Value).Tokens;

    private async Task UserAsync() => (await _harness.UserDirectory.CreateAsync(new NewUser("op.one", "Operator"), Password, _ctx, Ct)).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task WEB_U_013_A_disabled_web_client_can_neither_sign_in_nor_refresh_and_the_others_can()
    {
        await UserAsync();
        var signed = await SignedAsync(Web());
        _harness.Web = new WebClientOptions { Enabled = false };

        (await SignInAsync(Web())).Error.Code.Value.ShouldBe("identity.client_kind.disabled");
        (await SignInAsync(Web(), "wrong")).Error.Code.Value.ShouldBe("identity.client_kind.disabled", "the answer says nothing about the password");
        (await _harness.CreateAuthService().RefreshAsync(signed.RefreshToken, Web(), Ct)).Error.Code.Value.ShouldBe("identity.client_kind.disabled");
        (await SignInAsync(new ClientContext(ClientKind.Desktop, "desk"))).IsSuccess.ShouldBeTrue();

        // Switched on again: nothing was lost.
        _harness.Web = new WebClientOptions();
        (await _harness.CreateAuthService().RefreshAsync(signed.RefreshToken, Web(), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("::ffff:10.1.2.3", true)]
    [InlineData("fd00::7", true)]
    [InlineData("11.1.2.3", false)]
    [InlineData("::ffff:11.1.2.3", false)]
    [InlineData("fe80::7", false)]
    [InlineData(null, false)]
    public async Task WEB_U_014_Web_sessions_come_from_the_allowed_networks_only(string? from, bool allowed)
    {
        await UserAsync();
        var signed = await SignedAsync(Web());
        _harness.Web = new WebClientOptions { AllowedNetworks = [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("fd00::/8")] };

        var signIn = await SignInAsync(Web("other", from));
        var refresh = await _harness.CreateAuthService().RefreshAsync(signed.RefreshToken, Web(from: from), Ct);

        signIn.IsSuccess.ShouldBe(allowed);
        refresh.IsSuccess.ShouldBe(allowed);
        if (!allowed)
        {
            signIn.Error.Code.Value.ShouldBe("identity.web.network_not_allowed");
            refresh.Error.Code.Value.ShouldBe("identity.web.network_not_allowed");
            (await SignInAsync(new ClientContext(ClientKind.Desktop, "desk", RemoteIp: from is null ? null : IPAddress.Parse(from)))).IsSuccess.ShouldBeTrue("the web client only");

            // Back in an allowed network the session goes on.
            _harness.SessionRegistry.IsRevoked(signed.Session).ShouldBeFalse();
            (await _harness.CreateAuthService().RefreshAsync(signed.RefreshToken, Web(), Ct)).IsSuccess.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task WEB_U_015_With_a_provider_only_the_web_client_has_no_password()
    {
        await UserAsync();
        _harness.Web = new WebClientOptions { SsoOnly = true };

        (await SignInAsync(Web())).Error.Code.Value.ShouldBe("identity.web.sso_only");
        (await SignInAsync(Web(), "wrong")).Error.Code.Value.ShouldBe("identity.web.sso_only", "the answer says nothing about the password");
        (await SignInAsync(new ClientContext(ClientKind.Desktop, "desk"))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task WEB_U_016_One_session_too_many_ends_the_oldest_web_session_of_that_person()
    {
        await UserAsync();
        await _harness.UserDirectory.CreateAsync(new NewUser("op.two", "Other"), Password, _ctx, Ct);
        _harness.Web = new WebClientOptions { MaxSessionsPerUser = 2 };
        var desktop = await SignedAsync(new ClientContext(ClientKind.Desktop, "desk"));
        var other = (SignInOutcome.Signed)(await _harness.CreateAuthService().SignInLocalAsync(new SignInRequest("op.two", Password, Web("theirs")), Ct)).Value;
        var web = new List<TokenPair>();
        foreach (var instance in new[] { "a", "b", "c" })
        {
            _harness.Clock.Advance(TimeSpan.FromMinutes(1));
            web.Add(await SignedAsync(Web(instance)));
        }

        web.Select(w => _harness.SessionRegistry.IsRevoked(w.Session)).ShouldBe([true, false, false]);
        _harness.SessionRegistry.IsRevoked(desktop.Session).ShouldBeFalse();
        _harness.SessionRegistry.IsRevoked(other.Tokens.Session).ShouldBeFalse();
        (await _harness.SessionRegistry.GetAsync(web[0].Session, Ct)).Value.RevokedReason.ShouldBe(SessionEndReasons.SignedInElsewhere);
        var record = _harness.Audit.Of("identity.sessionRevoked").ShouldHaveSingleItem();
        record.Reason.ShouldBe(SessionEndReasons.SignedInElsewhere);
        record.Details.ShouldContain(d => d.Key == "sessionId" && d.Value == web[0].Session.ToString());
        record.Details.ShouldContain(d => d.Key == "bySession" && d.Value == web[2].Session.ToString());
    }

    [Fact]
    public void WEB_U_022_The_settings_are_read_and_a_wrong_one_stops_the_start()
    {
        var problems = new List<FieldError>();
        var bound = WebClientOptions.Bind(Configuration(("Web:Enabled", "false"), ("Web:AllowedNetworks:0", "10.0.0.0/8"), ("Web:SsoOnly", "true"), ("Web:MaxSessionsPerUser", "5"),
            ("Web:PublicUrl", "https://wp.example.com/"), ("Web:Hsts", "true")), problems);
        problems.ShouldBeEmpty();
        bound.Enabled.ShouldBeFalse();
        bound.AllowedNetworks.ShouldBe([IPNetwork.Parse("10.0.0.0/8")]);
        bound.SsoOnly.ShouldBeTrue();
        bound.MaxSessionsPerUser.ShouldBe(5);
        bound.PublicUrl.ShouldBe(new Uri("https://wp.example.com"));
        bound.Hsts.ShouldBeTrue();
        WebClientOptions.Bind(Configuration(("Web:PublicUrl", "http://localhost:5080")), problems).PublicUrl.ShouldNotBeNull();
        problems.ShouldBeEmpty();

        foreach (var (key, value, path) in new[]
        {
            ("Web:Enabled", "no", "/Web/Enabled"),
            ("Web:AllowedNetwork:0", "10.0.0.0/8", "/Web/AllowedNetwork"),
            ("Web:AllowedNetworks", "10.0.0.0/8", "/Web/AllowedNetworks"),
            ("Web:AllowedNetworks:0", "10.0.0.0/99", "/Web/AllowedNetworks/0"),
            ("Web:AllowedNetworks:0", "", "/Web/AllowedNetworks/0"),
            ("Web:MaxSessionsPerUser", "0", "/Web/MaxSessionsPerUser"),
            ("Web:PublicUrl", "http://wp.example.com", "/Web/PublicUrl"),
            ("Web:PublicUrl", "https://wp.example.com/watchpoint", "/Web/PublicUrl"),
            ("Web:Hsts", "true", "/Web/Hsts"),
        })
        {
            var found = new List<FieldError>();
            WebClientOptions.Bind(Configuration((key, value)), found);
            found.ShouldHaveSingleItem().Path.ShouldBe(path);
            IdentitySettings.Bind(Configuration((key, value)), Kernel.Ids.SiteId.From(Guid.CreateVersion7())).IsSuccess.ShouldBeFalse(key);
        }
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value))).Build();
}
