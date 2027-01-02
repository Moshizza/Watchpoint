namespace Watchpoint.Portal;

/// <summary>The settings of the portal, section <c>Portal</c> (spec LPT §14).</summary>
internal sealed class PortalOptions
{
    public const string Section = "Portal";

    /// <summary>The address people open, e.g. <c>https://licensing.example.com</c>; links in e-mails start with it.</summary>
    public string PublicUrl { get; set; } = "";

    /// <summary>The folder of the keys that protect cookies and second factors. Required outside development.</summary>
    public string? KeysFolder { get; set; }

    /// <summary>The addresses of the reverse proxies whose <c>X-Forwarded-For</c> is believed. None: the header is ignored.</summary>
    public string[] KnownProxies { get; set; } = [];

    /// <summary>Sign-in requests per minute and address.</summary>
    public int SignInsPerMinute { get; set; } = 10;

    /// <summary>All requests per minute and address.</summary>
    public int RequestsPerMinute { get; set; } = 300;

    /// <summary>Licence requests that sites send, per hour and address.</summary>
    public int SiteRequestsPerHour { get; set; } = 30;

    /// <summary>A licence with more device units than this needs the approval of two people. None: one is enough.</summary>
    public int? SecondApprovalAbove { get; set; }

    /// <summary>A request that waits longer than this for a decision is shown as late in the queue.</summary>
    public int ReviewWithinHours { get; set; } = 48;

    /// <summary>Reviewers are told when a site runs a version below this one.</summary>
    public string? OldestVersion { get; set; }

    public SignerClientOptions Signer { get; set; } = new();

    public CheckInOptions CheckIn { get; set; } = new();

    public PushRelayOptions PushRelay { get; set; } = new();

    public StaffSignInOptions StaffSignIn { get; set; } = new();

    public MailOptions Mail { get; set; } = new();

    public TelemetryOptions Telemetry { get; set; } = new();
}

/// <summary>The signer (§7). Without an address approved requests wait.</summary>
internal sealed class SignerClientOptions
{
    /// <summary>For example <c>https://signer:8443</c>.</summary>
    public string? Address { get; set; }

    /// <summary>The SHA-256 fingerprint of the signer's certificate, in hex.</summary>
    public string ServerFingerprint { get; set; } = "";

    /// <summary>The portal's certificate for the signer and its key, as PEM files.</summary>
    public string Certificate { get; set; } = "";

    public string CertificateKey { get; set; } = "";

    /// <summary>The key that signs now. The product must have its public half already.</summary>
    public string KeyId { get; set; } = "";
}

/// <summary>The key that signs the answers to check-ins (§8). Without one no check-in is answered.</summary>
internal sealed class CheckInOptions
{
    /// <summary>The product must have its public half already.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>The private key in base64: a secret, from a file.</summary>
    public string Key { get; set; } = "";
}

/// <summary>The push relay for phones (§8.1). Without a key no site gets a code for it.</summary>
internal sealed class PushRelayOptions
{
    /// <summary>The id under which the relay knows the key.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>The private key in base64: a secret, from a file, and used for nothing else.</summary>
    public string Key { get; set; } = "";

    /// <summary>Where the relay is told which licences were taken back, e.g. <c>https://push.example.com</c>.</summary>
    public string? Address { get; set; }
}

/// <summary>The company's sign-in provider (OpenID Connect). Without an authority nobody of the staff can sign in.</summary>
internal sealed class StaffSignInOptions
{
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>The values of the claim <c>amr</c> that prove a second factor; <c>mfa</c> when empty.</summary>
    public string[] SecondFactorMethods { get; set; } = [];

    /// <summary>The provider's id (<c>sub</c>) of the person who becomes <c>staff.admin</c> while there is none.</summary>
    public string? FirstAdministrator { get; set; }
}

/// <summary>Where metrics and traces go (§11). Without an endpoint they go nowhere.</summary>
internal sealed class TelemetryOptions
{
    /// <summary>The OTLP address (gRPC) of the company's collector, e.g. <c>http://collector.example.com:4317</c>.</summary>
    public string? Endpoint { get; set; }
}

/// <summary>The company's mail server. Without a host no e-mail is sent.</summary>
internal sealed class MailOptions
{
    public string? Host { get; set; }

    public int Port { get; set; } = 587;

    public string? User { get; set; }

    public string? Password { get; set; }

    public string From { get; set; } = "";
}
