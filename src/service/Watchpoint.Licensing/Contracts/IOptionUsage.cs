namespace Watchpoint.Licensing.Contracts;

/// <summary>Whether the site uses an option (<c>opt.*</c>), given by the host for each module that has one (spec LIC §6).</summary>
public interface IOptionUsage
{
    /// <summary>Gets the key of the option.</summary>
    string OptionKey { get; }

    /// <summary>Looks whether it is used now.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether, or <see langword="null"/> when this node cannot say.</returns>
    Task<OptionUse?> LookAsync(CancellationToken ct);
}

/// <summary>The use of an option.</summary>
/// <param name="InUse">Whether something published is switched on that needs it.</param>
/// <param name="Running">Whether it runs on this node; <see langword="null"/> when another node has it, or nobody can say.</param>
public sealed record OptionUse(bool InUse, bool? Running = null);
