using System.Globalization;
using System.Reflection;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The release date of the running version, held against the <c>supportUntil</c> of a perpetual licence (spec LIC §7.4).</summary>
internal interface IReleaseDateProvider
{
    /// <summary>Gets the running version's release date.</summary>
    /// <returns>The release date, or <see langword="null"/> when this build does not know it.</returns>
    DateOnly? GetReleaseDate();
}

/// <summary>The day, in UTC, of the commit the program was built from. The build writes it into the assembly (Watchpoint.Licensing.csproj).</summary>
/// <param name="assembly">The assembly that has it; this one by default.</param>
internal sealed class CommitReleaseDate(Assembly? assembly = null) : IReleaseDateProvider
{
    /// <summary>The key of the assembly metadata.</summary>
    public const string Key = "CommitDate";

    private readonly DateOnly? _date = Read((assembly ?? typeof(CommitReleaseDate).Assembly).GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == Key)?.Value);

    /// <inheritdoc />
    public DateOnly? GetReleaseDate() => _date;

    /// <summary>The day in UTC of a time with its offset, or <see langword="null"/> when the text is none.</summary>
    public static DateOnly? Read(string? text) =>
        DateTimeOffset.TryParseExact(text?.Trim(), "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            || DateTimeOffset.TryParseExact(text?.Trim(), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at)
            ? DateOnly.FromDateTime(at.UtcDateTime) : null;
}
