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
}
