using System.Collections.Concurrent;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary><see cref="IDefaultAlarmRules"/> over the <see cref="TemplateInstaller"/>.</summary>
/// <param name="installer">The installer.</param>
/// <param name="catalog">The type catalogue.</param>
/// <param name="time">The clock.</param>
/// <param name="revisions">Says whether other nodes evaluate rules too; <see langword="null"/> in a host without storage.</param>
internal sealed class DefaultAlarmRules(TemplateInstaller installer, ITypeCatalog catalog, TimeProvider time, IConfigurationRevisions? revisions = null) : IDefaultAlarmRules
{
    /// <summary>
    /// In which time the other nodes of a cluster have read a rule that was made here or there: they compare every 2 s (spec STO §7.4). No node is asked, so
    /// one that is away holds up nobody.
    /// </summary>
    internal static readonly TimeSpan OtherNodes = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<TypeId, byte> _ready = new();

    /// <inheritdoc />
    public async Task EnsureAsync(IReadOnlyCollection<TypeId> types, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(types);
        HashSet<TypeId> asked = [.. types.Where(t => !_ready.ContainsKey(t))];
        if (asked.Count == 0)
        {
            return;
        }

        if (catalog.List(new TypeQuery(Role: TypeRole.Device)).Any(t => asked.Contains(t.Ref.Id) && t.DefaultAlarmRules.Count > 0))
        {
            await installer.InstallAsync(ct).ConfigureAwait(false);
            if (revisions is { HasOtherNodes: true })
            {
                await Task.Delay(OtherNodes, time, ct).ConfigureAwait(false);
            }
        }

        foreach (var type in asked)
        {
            _ready.TryAdd(type, 0);
        }
    }
}
