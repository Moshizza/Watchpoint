using System.Globalization;
using System.Text;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>
/// Rules for the workstation name that a client gives itself (spec IDN §12): a text of a stranger. It is stored and shown, always as
/// not verified; it is no identity and opens nothing.
/// </summary>
public static class WorkstationNames
{
    /// <summary>The maximum length (UTF-16 code units, after NFC normalisation).</summary>
    public const int MaxLength = 100;

    /// <summary>
    /// Checks a name: at most <see cref="MaxLength"/> characters, none of them a control, formatting (text direction, zero width),
    /// line or paragraph separator character.
    /// </summary>
    /// <param name="value">The name; blank is none.</param>
    /// <param name="path">JSON Pointer of the field, for the field error.</param>
    /// <param name="name">The name to store: normalised and trimmed, or <see langword="null"/>.</param>
    /// <returns>The error, or <see langword="null"/> when the name can be used.</returns>
    public static FieldError? Check(string? value, string path, out string? name)
    {
        ArgumentNullException.ThrowIfNull(path);
        name = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Before anything else: also a very long text costs nothing.
        if (value.Length > MaxLength * 4)
        {
            return FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", MaxLength));
        }

        for (var i = 0; i < value.Length; i += char.IsSurrogatePair(value, i) ? 2 : 1)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(value, i) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat);
            }
        }

        var normalized = value.Normalize(NormalizationForm.FormC).Trim();
        if (normalized.Length > MaxLength)
        {
            return FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", MaxLength));
        }

        name = normalized;
        return null;
    }
}
