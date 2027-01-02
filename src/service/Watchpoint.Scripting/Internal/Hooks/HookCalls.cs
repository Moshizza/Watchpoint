using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>A signed request to a webhook: what makes the same one the same.</summary>
/// <param name="Script">The script.</param>
/// <param name="Hook">The name of the webhook.</param>
/// <param name="Id">The id of the sender, or the signature.</param>
internal readonly record struct HookCall(Guid Script, string Hook, string Id);

/// <summary>The requests that were taken, and what was answered (SCR §8): the same one starts a handler once, on whichever node.</summary>
internal interface IHookCalls
{
    /// <summary>Takes a request, in one step: of two that ask at once one is told yes.</summary>
    /// <param name="call">The request.</param>
    /// <param name="now">The time.</param>
    /// <param name="until">How long the same one is known at least; one that came again with a later signature is known for longer.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether it is new; if not, the answer to it, once there is one.</returns>
    Task<(bool IsNew, HookAnswer? Kept)> TakeAsync(HookCall call, DateTimeOffset now, DateTimeOffset until, CancellationToken ct);

    /// <summary>Keeps the answer.</summary>
    Task KeepAsync(HookCall call, HookAnswer answer, CancellationToken ct);

    /// <summary>The handler did not start: the same request may come again.</summary>
    Task ReleaseAsync(HookCall call, CancellationToken ct);

    /// <summary>Deletes what is over.</summary>
    Task TidyAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>The requests in the database.</summary>
internal sealed class HookCalls(IDbContextFactory<ScriptingDbContext> factory) : IHookCalls
{
    public async Task<(bool IsNew, HookAnswer? Kept)> TakeAsync(HookCall call, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var taken = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wp_scripting.hook_calls AS known (script_id, hook, call_id, until) VALUES ({call.Script}, {call.Hook}, {call.Id}, {until.ToUniversalTime()})
            ON CONFLICT (script_id, hook, call_id) DO UPDATE SET until = excluded.until, answer = NULL WHERE known.until < {now.ToUniversalTime()}
            """, ct).ConfigureAwait(false);
        if (taken == 1)
        {
            return (true, null);
        }

        // Signed anew it is fresh for longer, so it is known for longer.
        await Of(db, call).Where(c => c.Until < until.ToUniversalTime()).ExecuteUpdateAsync(c => c.SetProperty(x => x.Until, until.ToUniversalTime()), ct).ConfigureAwait(false);
        var answer = await Of(db, call).Select(c => c.Answer).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return (false, answer is null ? null : JsonSerializer.Deserialize<HookAnswer>(answer));
    }

    public async Task KeepAsync(HookCall call, HookAnswer answer, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(answer);
        await Of(db, call).ExecuteUpdateAsync(c => c.SetProperty(x => x.Answer, json), ct).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(HookCall call, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await Of(db, call).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    public async Task TidyAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.HookCalls.Where(c => c.Until < now.ToUniversalTime()).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    private static IQueryable<HookCallRecord> Of(ScriptingDbContext db, HookCall call) => db.HookCalls.Where(c => c.ScriptId == call.Script && c.Hook == call.Hook && c.CallId == call.Id);
}
