using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Bi;

/// <summary>One database with views for BI tools.</summary>
internal sealed record BiDatabase(DatabaseDefinition Database, IBiAccess Access);

/// <summary>The databases of the stores that the views read: one on most sites (spec RPT §7.1).</summary>
internal sealed class BiDatabases(IStoreConnectionFactory connections)
{
    private static readonly StoreKind[] _stores = [StoreKind.Configuration, StoreKind.History, StoreKind.Audit];

    public IReadOnlyList<BiDatabase> All() =>
    [
        .. _stores.GroupBy(s => connections.GetDatabase(s).Key, StringComparer.Ordinal)
            .Select(g => new BiDatabase(connections.GetDatabase(g.First()), connections.GetProvider(g.First()).CreateBiAccess(connections.GetDatabase(g.First()), [.. g]))),
    ];
}

/// <summary>
/// The access of BI tools, as an administrator sets it (spec RPT §7.1). The password is made here, given back once and kept nowhere: the database has a
/// verifier of it, the logs and the audit trail have nothing.
/// </summary>
internal sealed partial class BiAccessService(BiDatabases databases, IAuditSink audit, IUserNames names, ILogger<BiAccessService> logger) : IDisposable
{
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>With 62 letters about 256 bits.</summary>
    private const int Length = 43;

    private readonly SemaphoreSlim _one = new(1, 1);

    public void Dispose() => _one.Dispose();

    public async Task<Result<IReadOnlyList<(DatabaseDefinition Database, BiAccessState State)>>> StateAsync(CancellationToken ct)
    {
        try
        {
            return Result.Success(await ReadAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsDatabase(ex))
        {
            LogFailed(ex);
            return ReportErrors.BiFailed();
        }
    }

    /// <summary>Lets the role sign in with a new password only.</summary>
    /// <returns>The password.</returns>
    public Task<Result<string>> SetPasswordAsync(string? seen, ICurrentUser user, CancellationToken ct) => ChangeAsync(async () =>
    {
        // Looked at first, so that nothing is changed in one database when another one refuses.
        var states = await ReadAsync(ct).ConfigureAwait(false);
        var refused = states.Any(s => s.State.Unsafe) ? BiAccessOutcome.RoleUnsafe
            : states.Any(s => !s.State.CanManage) ? BiAccessOutcome.NotAllowed
            : states.Any(s => !s.State.ViewsReady) ? BiAccessOutcome.NotReady
            : BiAccessOutcome.Done;
        if (refused == BiAccessOutcome.Done && VersionOf(states.Select(s => s.State)) != seen)
        {
            refused = BiAccessOutcome.Changed;
        }

        if (refused != BiAccessOutcome.Done)
        {
            return ErrorOf(refused);
        }

        var password = RandomNumberGenerator.GetString(Letters, Length);
        var error = await AuditedAsync(states.Any(s => s.State.Enabled) ? "reports.biPasswordRenewed" : "reports.biPasswordSet", user, (access, state, version) => access.EnableAsync(password, state.Version, version, ct), states, ct).ConfigureAwait(false);
        return error is null ? Result.Success(password) : error;
    }, ct);

    /// <summary>Nobody signs in with the role any more.</summary>
    public Task<Result<string>> DisableAsync(ICurrentUser user, CancellationToken ct) => ChangeAsync(async () =>
    {
        var states = await ReadAsync(ct).ConfigureAwait(false);
        return states.Any(s => s.State is { RoleExists: true, CanManage: false })
            ? ErrorOf(BiAccessOutcome.NotAllowed)
            : await AuditedAsync("reports.biDisabled", user, (access, _, version) => access.DisableAsync(version, ct), states, ct).ConfigureAwait(false) is { } error ? error : Result.Success(string.Empty);
    }, ct);

    /// <summary>What a person has seen of the access, in one word.</summary>
    internal static string VersionOf(IEnumerable<BiAccessState> states) => string.Join('.', states.Select(s => s.Version ?? "0"));

    private static Error ErrorOf(BiAccessOutcome outcome) => outcome switch
    {
        BiAccessOutcome.NotAllowed => ReportErrors.BiNotAllowed(),
        BiAccessOutcome.RoleUnsafe => ReportErrors.BiRoleUnsafe(),
        BiAccessOutcome.Changed => ReportErrors.BiChanged(),
        _ => ReportErrors.BiNotReady(),
    };

    private static bool IsDatabase(Exception exception) => exception is DbException or TimeoutException;

    private async Task<IReadOnlyList<(DatabaseDefinition Database, BiAccessState State)>> ReadAsync(CancellationToken ct)
    {
        List<(DatabaseDefinition, BiAccessState)> states = [];
        foreach (var database in databases.All())
        {
            states.Add((database.Database, await database.Access.StateAsync(ct).ConfigureAwait(false)));
        }

        return states;
    }

    private async Task<Result<string>> ChangeAsync(Func<Task<Result<string>>> change, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await change().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDatabase(ex))
        {
            LogFailed(ex);
            return ReportErrors.BiFailed();
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>It is in the audit trail before anything changes, and again when it failed.</summary>
    private async Task<Error?> AuditedAsync(string action, ICurrentUser user, Func<IBiAccess, BiAccessState, string, Task<BiAccessOutcome>> change,
        IReadOnlyList<(DatabaseDefinition Database, BiAccessState State)> states, CancellationToken ct)
    {
        await AuditAsync(action, AuditOutcome.Success, user, ct).ConfigureAwait(false);
        var done = false;
        try
        {
            var version = Guid.CreateVersion7().ToString("N");
            foreach (var (database, (_, state)) in databases.All().Zip(states))
            {
                if (await change(database.Access, state, version).ConfigureAwait(false) is not BiAccessOutcome.Done and var refused)
                {
                    return ErrorOf(refused);
                }
            }

            done = true;
            return null;
        }
        finally
        {
            if (!done)
            {
                await AuditAsync(action, AuditOutcome.Failure, user, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private ValueTask AuditAsync(string action, AuditOutcome outcome, ICurrentUser user, CancellationToken ct) =>
        audit.WriteAsync(new AuditRecord(new AuditAction(action), outcome, AuditActor.User(user.UserId.Value, names.NameOf(user.UserId) ?? user.UserId.Value.ToString("D")),
            [], null, null, AuditSeverity.Critical), ct);

    [LoggerMessage(EventId = 3281, Level = LogLevel.Warning, Message = "The access for BI tools could not be read or changed")]
    private partial void LogFailed(Exception exception);
}
