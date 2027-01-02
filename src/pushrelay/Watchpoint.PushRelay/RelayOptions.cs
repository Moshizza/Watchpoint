namespace Watchpoint.PushRelay;

/// <summary>The settings of the relay, section <c>PushRelay</c> (spec PSH §3.4).</summary>
internal sealed class RelayOptions
{
    public const string Section = "PushRelay";

    /// <summary>The addresses that a site may use, the best one first. A site is told them when it registers.</summary>
    public string[] PublicUrls { get; set; } = [];

    /// <summary>The public keys (base64) with which the portal signs registration codes, by their ids.</summary>
    public Dictionary<string, string> RegistrationKeys { get; set; } = [];

    /// <summary>The key (base64, 32 bytes) under which the tokens of the phones are stored: a secret, the same for all instances.</summary>
    public string TokenKey { get; set; } = "";

    /// <summary>The apps whose tokens are taken: bundle id at Apple, package name at Google.</summary>
    public string[] Apps { get; set; } = [];

    /// <summary>The most phones of one site.</summary>
    public int TokensPerSite { get; set; } = 20_000;

    /// <summary>The addresses or networks (<c>10.0.0.0/8</c>) of the reverse proxies whose <c>X-Forwarded-For</c> is believed. None: the header is ignored.</summary>
    public string[] KnownProxies { get; set; } = [];

    /// <summary>Requests of a site per minute, and wrong ones of an address.</summary>
    public int RequestsPerMinute { get; set; } = 600;

    /// <summary>Registrations per minute and address.</summary>
    public int RegistrationsPerMinute { get; set; } = 10;

    public QuotaOptions Quota { get; set; } = new();

    /// <summary>How long Apple or Google has for one message.</summary>
    public TimeSpan MessageTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one call of a site may take. What is not handed over by then has the result <c>error</c>.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public AppleOptions Apns { get; set; } = new();

    public GoogleOptions Fcm { get; set; } = new();

    /// <summary>The OTLP address (gRPC) of the company's collector. None: metrics go nowhere.</summary>
    public string? TelemetryEndpoint { get; set; }
}

/// <summary>The messages of a site (§3.6): each phone counts.</summary>
internal sealed class QuotaOptions
{
    public int PerMinute { get; set; } = 600;

    public int PerDay { get; set; } = 10_000;

    public int CriticalPerMinute { get; set; } = 3_000;

    public int CriticalPerDay { get; set; } = 50_000;
}

/// <summary>Apple's push service. Without a key its phones get nothing.</summary>
internal sealed class AppleOptions
{
    public string Address { get; set; } = "https://api.push.apple.com";

    public string TeamId { get; set; } = "";

    public string KeyId { get; set; } = "";

    /// <summary>The text of the <c>.p8</c> file: a secret.</summary>
    public string Key { get; set; } = "";

    /// <summary>The apps to which Apple gave the right to critical alerts, which sound also when the phone is silent.</summary>
    public string[] CriticalAlertApps { get; set; } = [];
}

/// <summary>Google's push service. Without an account its phones get nothing.</summary>
internal sealed class GoogleOptions
{
    public string Address { get; set; } = "https://fcm.googleapis.com";

    /// <summary>The text of the file of the service account (JSON): a secret.</summary>
    public string ServiceAccount { get; set; } = "";
}
