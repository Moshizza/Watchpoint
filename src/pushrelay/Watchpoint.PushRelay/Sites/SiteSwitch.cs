using Microsoft.EntityFrameworkCore;
using Watchpoint.PushRelay.Storage;

namespace Watchpoint.PushRelay.Sites;

/// <summary>The commands of the staff: <c>site &lt;id&gt; off</c>, <c>site &lt;id&gt; on</c> and <c>site &lt;id&gt;</c> (spec PSH §3.7).</summary>
internal static class SiteSwitch
{
    /// <returns>Whether the command was understood and the site is known.</returns>
    public static async Task<bool> RunAsync(IServiceProvider services, string[] args, TextWriter output, CancellationToken ct)
    {
        if (args is not ([_] or [_, "on" or "off"]) || !Guid.TryParse(args[0], out var id))
        {
            await output.WriteLineAsync("site <id> [on|off]");
            return false;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        if (await db.Sites.SingleOrDefaultAsync(s => s.Id == id, ct) is not { } site)
        {
            await output.WriteLineAsync("There is no such site.");
            return false;
        }

        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        if (args is [_, var wanted])
        {
            site.DisabledAt = wanted == "on" ? null : site.DisabledAt ?? now;
            await db.SaveChangesAsync(ct);
        }

        var phones = await db.Tokens.CountAsync(t => t.SiteId == id, ct);
        var days = await db.QuotaUses.Where(u => u.SiteId == id && u.Daily).OrderBy(u => u.Since).ThenBy(u => u.Critical).ToListAsync(ct);
        await output.WriteLineAsync(FormattableString.Invariant($"Site {site.Id}, licence {site.LicenceId}: {(site.DisabledAt is { } at ? $"off since {at:u}" : "on")}, {phones} phones"));
        foreach (var day in days)
        {
            await output.WriteLineAsync(FormattableString.Invariant($"{day.Since:yyyy-MM-dd} {(day.Critical ? "critical" : "others")} {day.Used}"));
        }

        return true;
    }
}
