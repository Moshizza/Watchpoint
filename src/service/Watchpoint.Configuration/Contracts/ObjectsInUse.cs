namespace Watchpoint.Configuration.Contracts;

/// <summary>An object that uses another one (spec CFG §5).</summary>
/// <param name="Kind">What it is: its configuration object type, or <c>&lt;module&gt;.&lt;object&gt;</c> when it has none.</param>
/// <param name="Id">The object.</param>
/// <param name="Name">Its name.</param>
/// <param name="Permission">The permission that shows it: who does not hold it is told only that there is one more.</param>
public sealed record ObjectUse(string Kind, Guid Id, string Name, string Permission);

/// <summary>
/// The problem of an object that cannot go because others use it, with the list of them: args <c>count</c> (all of them) and
/// <c>references</c> (<c>[{ kind, id, name }]</c>, at most <see cref="MaxListed"/>). A draft keeps the permission each one needs; the API
/// shows a reader only those they may see, and how many <c>more</c> there are. A publish it stops answers <c>409</c> with its code.
/// </summary>
public static class ObjectsInUse
{
    /// <summary>The most users a problem lists.</summary>
    public const int MaxListed = 100;

    internal const string References = "references";
    internal const string Count = "count";
    internal const string More = "more";
    internal const string Permission = "permission";

    /// <summary>Creates the problem.</summary>
    /// <param name="code">The code.</param>
    /// <param name="path">The JSON pointer of the value that goes, or <see langword="null"/> for the whole object.</param>
    /// <param name="users">The objects that use it.</param>
    /// <param name="args">Other arguments of the message.</param>
    /// <returns>The problem, an error.</returns>
    public static Problem Problem(string code, string? path, IReadOnlyList<ObjectUse> users, params (string Name, object? Value)[] args)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(args);
        var all = args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal);
        all[Count] = users.Count;
        all[References] = users.Take(MaxListed).Select(object? (u) => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = u.Kind,
            ["id"] = u.Id.ToString("D"),
            ["name"] = u.Name,
            [Permission] = u.Permission,
        }).ToList();
        return new Problem(ProblemSeverity.Error, code, all, null, path, []);
    }

    /// <summary>Whether a problem says that others use the object.</summary>
    internal static bool Is(Problem problem) => problem.Args.ContainsKey(References) && problem.Args.ContainsKey(Count);
}
