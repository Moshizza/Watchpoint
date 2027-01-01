namespace Watchpoint.Licensing.Contracts;

/// <summary>Whether a node has a key in its security chip that a licence can name, and if not, why (spec LIC §5.4).</summary>
public enum ChipState
{
    /// <summary>The node has a key.</summary>
    Present,

    /// <summary>The machine has no TPM 2.0 chip, or it is switched off.</summary>
    Missing,

    /// <summary>A virtual machine or a container: its chip, if any, can move and be copied with it.</summary>
    Virtual,

    /// <summary>There is a chip, but it does not answer or the service may not use it.</summary>
    Unusable,

    /// <summary>This version does not use the chip on this system.</summary>
    NotSupported,
}
