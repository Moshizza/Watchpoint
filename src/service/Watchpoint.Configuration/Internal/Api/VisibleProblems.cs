using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Api;

/// <summary>
/// The problems of a draft as one reader may see them. A draft has several readers (owner, collaborators, approvers), so the objects of an
/// <see cref="ObjectsInUse"/> problem are kept with the permission each needs, and chosen at every read.
/// </summary>
internal static class VisibleProblems
{
    /// <summary>Keeps the objects the reader may see; <see cref="Shown"/> then counts the others.</summary>
    /// <param name="problems">The stored problems.</param>
    /// <param name="reader">The reader.</param>
    /// <param name="authorizer">The rights check.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The problems for the reader.</returns>
    public static async Task<IReadOnlyList<Problem>> ForAsync(IReadOnlyList<Problem> problems, UserId reader, IConfigurationAuthorizer authorizer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(problems);
        ArgumentNullException.ThrowIfNull(authorizer);
        if (!problems.Any(ObjectsInUse.Is))
        {
            return problems;
        }

        var visible = new List<Problem>(problems.Count);
        foreach (var problem in problems)
        {
            if (!ObjectsInUse.Is(problem))
            {
                visible.Add(problem);
                continue;
            }

            var shown = new List<object?>();
            foreach (var user in Users(problem.Args))
            {
                if (await MaySeeAsync(user, reader, authorizer, ct).ConfigureAwait(false))
                {
                    shown.Add(user.Where(v => v.Key != ObjectsInUse.Permission).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal));
                }
            }

            visible.Add(problem with { Args = new Dictionary<string, object?>(problem.Args, StringComparer.Ordinal) { [ObjectsInUse.References] = shown } });
        }

        return visible;
    }

    /// <summary>The arguments as sent: an object nobody checked for the reader (it still has its permission) is left out, and <c>more</c> says how many are missing.</summary>
    /// <param name="args">The arguments.</param>
    /// <returns>The arguments to send.</returns>
    public static IReadOnlyDictionary<string, object?> Shown(IReadOnlyDictionary<string, object?> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!args.ContainsKey(ObjectsInUse.References) || !args.TryGetValue(ObjectsInUse.Count, out var count) || count is not int all)
        {
            return args;
        }

        var shown = Users(args).Where(u => !u.ContainsKey(ObjectsInUse.Permission)).ToList<object?>();
        return new Dictionary<string, object?>(args, StringComparer.Ordinal) { [ObjectsInUse.References] = shown, [ObjectsInUse.More] = Math.Max(0, all - shown.Count) };
    }

    private static IEnumerable<IReadOnlyDictionary<string, object?>> Users(IReadOnlyDictionary<string, object?> args) =>
        args[ObjectsInUse.References] is IEnumerable<object?> users ? users.OfType<IReadOnlyDictionary<string, object?>>() : [];

    private static async ValueTask<bool> MaySeeAsync(IReadOnlyDictionary<string, object?> user, UserId reader, IConfigurationAuthorizer authorizer, CancellationToken ct) =>
        user.GetValueOrDefault(ObjectsInUse.Permission) is string permission && PermissionCode.Parse(permission).TryGetValue(out var code, out _)
        && user.GetValueOrDefault("kind") is string kind && Guid.TryParse(user.GetValueOrDefault("id") as string, out var id)
        && await authorizer.IsAllowedAsync(reader, code, new ConfigObjectRef(kind, id), ct).ConfigureAwait(false);
}
