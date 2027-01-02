namespace Watchpoint.Licensing.Contracts;

/// <summary>Why a part of the hardware footprint has no value (spec LIC §5.1).</summary>
public enum PartAbsence
{
    /// <summary>The machine does not have it, or does not name it.</summary>
    Missing,

    /// <summary>The maker left a text there that is no number.</summary>
    Placeholder,

    /// <summary>The service may not read it.</summary>
    NotAllowed,

    /// <summary>It could not be read.</summary>
    Unreadable,
}
