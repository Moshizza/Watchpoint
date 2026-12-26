namespace Watchpoint.Portal.Signer;

/// <summary>The settings of the signer, section <c>Signer</c> (spec LPT §14).</summary>
internal sealed class SignerOptions
{
    public const string Section = "Signer";

    public int Port { get; set; } = 8443;

    /// <summary>The signer's own certificate and its key, as PEM files.</summary>
    public string Certificate { get; set; } = "";

    public string CertificateKey { get; set; } = "";

    /// <summary>The SHA-256 fingerprints of the client certificates that may ask, in hex; nobody else is answered.</summary>
    public string[] Clients { get; set; } = [];

    /// <summary>The file with every signature. The signer only adds to it and reads it when it starts.</summary>
    public string SignatureFile { get; set; } = "";

    public int SignaturesPerHour { get; set; } = 60;

    public Pkcs11Options Pkcs11 { get; set; } = new();

    public KeyFileOptions KeyFile { get; set; } = new();
}

/// <summary>An HSM or a hardware token. The label of the private key in it is the key id.</summary>
internal sealed class Pkcs11Options
{
    /// <summary>The path of the maker's PKCS#11 library.</summary>
    public string? Library { get; set; }

    public string TokenLabel { get; set; } = "";

    public string Pin { get; set; } = "";

    /// <summary>The number of the Ed25519 mechanism; the standard's <c>CKM_EDDSA</c>. A maker can have its own.</summary>
    public ulong Mechanism { get; set; } = 0x1057;
}

/// <summary>An encrypted key file, for tests and for setting up; a signer in production refuses it.</summary>
internal sealed class KeyFileOptions
{
    public string? Path { get; set; }

    /// <summary>Two of the three passphrases.</summary>
    public string[] Passphrases { get; set; } = [];
}
