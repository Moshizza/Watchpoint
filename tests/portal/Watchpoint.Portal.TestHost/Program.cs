using Watchpoint.Licensing.Format;
using Watchpoint.Portal;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Issuance;

// The shipped portal has no setting that adds a key, and it must not get one for a test. So the tests start this program in its container.
var key = new EmbeddedKey(Environment.GetEnvironmentVariable("TEST_KEY_ID")!, Convert.FromBase64String(Environment.GetEnvironmentVariable("TEST_PUBLIC_KEY")!), null, null);
var answers = new EmbeddedKey(Environment.GetEnvironmentVariable("Portal__CheckIn__KeyId")!, Convert.FromBase64String(Environment.GetEnvironmentVariable("TEST_ANSWER_KEY")!), null, null);
await using var app = PortalApp.Build(args, builder => builder.Services
    .AddSingleton(new ProductReader(document => LicenceDocument.Parse(document, new TrustedKeys([key]))))
    .AddSingleton(new ProductAnswerReader(answer => CheckInAnswerDocument.Verify(answer, new TrustedKeys([answers], forLicences: false)))));
await app.RunAsync();
