using Watchpoint.Licensing.Format;
using Watchpoint.Portal;
using Watchpoint.Portal.Issuance;

// The shipped portal has no setting that adds a key, and it must not get one for a test. So the tests start this program in its container.
var key = new EmbeddedKey(Environment.GetEnvironmentVariable("TEST_KEY_ID")!, Convert.FromBase64String(Environment.GetEnvironmentVariable("TEST_PUBLIC_KEY")!), null, null);
await using var app = PortalApp.Build(args, builder => builder.Services.AddSingleton(new ProductReader(document => LicenceDocument.Parse(document, new TrustedKeys([key])))));
await app.RunAsync();
