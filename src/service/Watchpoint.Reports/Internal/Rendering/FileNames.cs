using System.Globalization;
using System.Text;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>Names of files and sheets made from titles.</summary>
internal static class FileNames
{
    /// <summary>A title as part of a file name: letters and digits of any language, the rest as single hyphens, at most 60 characters.</summary>
    public static string Safe(string title)
    {
        var name = new StringBuilder();
        foreach (var c in title)
        {
            if (char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                name.Append(c);
            }
            else if (name.Length > 0 && name[^1] != '-')
            {
                name.Append('-');
            }

            if (name.Length == 60)
            {
                break;
            }
        }

        return name.ToString().Trim('-') is { Length: > 0 } safe ? safe : "report";
    }

    /// <summary>A title as the name of a sheet: at most 31 characters, none that Excel refuses, different from the others.</summary>
    public static string Sheet(string title, ISet<string> used)
    {
        var clean = new string([.. title.Select(c => c is '[' or ']' or ':' or '*' or '?' or '/' or '\\' || char.IsControl(c) || char.IsSurrogate(c) ? ' ' : c)]).Trim().Trim('\'').Trim();
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        clean = clean.Length == 0 ? "Data" : clean;
        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? string.Empty : " " + n.ToString(CultureInfo.InvariantCulture);
            var name = clean[..Math.Min(clean.Length, 31 - suffix.Length)].TrimEnd().TrimEnd('\'') + suffix;
            if (used.Add(name))
            {
                return name;
            }
        }
    }
}
