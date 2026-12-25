using System.Globalization;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Storage;

/// <summary>Writes and commits the changes of a direct write; what is in memory changes after it, never before.</summary>
/// <param name="write">The changes.</param>
/// <param name="ct">Cancellation.</param>
/// <returns>A task.</returns>
internal delegate Task CommitAlarms(AlarmConfigWrite write, CancellationToken ct);

/// <summary>
/// The direct writes of the alarm configuration, without a publish (spec ALM §8, STO §7.4): checked against what every node wrote, and in one
/// transaction.
/// </summary>
/// <param name="writer">The writer of the module, which a publish uses too.</param>
/// <param name="direct">The direct writes of the storage module; <see langword="null"/> in a host without storage.</param>
internal sealed class AlarmWrites(IAlarmConfigWriter writer, IConfigurationWriter? direct = null)
{
    /// <summary>Over plain stores in memory, for a service that is given no other.</summary>
    /// <param name="rules">The rule store, or <see langword="null"/> for a service that writes none.</param>
    /// <param name="procedures">The procedure store, or <see langword="null"/> for a service that writes none.</param>
    /// <returns>The writes.</returns>
    public static AlarmWrites Over(IAlarmRuleStore? rules, IProcedureStore? procedures) =>
        new(new StoreAlarmConfigWriter(rules ?? new InMemoryAlarmRuleStore(), procedures ?? new InMemoryProcedureStore()));

    /// <summary>The refusal of a change that was made on another version than the one in force, or <see langword="null"/>.</summary>
    /// <param name="expected">The version the change was made on, or <see langword="null"/> when it does not say.</param>
    /// <param name="current">The version in force.</param>
    /// <returns><c>common.version.conflict</c>, or <see langword="null"/>.</returns>
    public static Error? Stale(long? expected, long? current) => expected is { } e && current is { } c && e != c
        ? CommonErrors.VersionConflict(e.ToString(CultureInfo.InvariantCulture), c.ToString(CultureInfo.InvariantCulture))
        : null;

    /// <summary>
    /// Runs a check and its write. <paramref name="write"/> may run more than once (<see cref="IConfigurationWriter"/>): it changes nothing before the commit,
    /// and takes the gates of the module itself.
    /// </summary>
    /// <typeparam name="T">What it answers.</typeparam>
    /// <param name="write">The check, the commit, and what follows it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer, or why nothing was written.</returns>
    public Task<Result<T>> RunAsync<T>(Func<CommitAlarms, CancellationToken, Task<Result<T>>> write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        return direct is null
            ? write((changes, token) => writer.WriteAsync(changes, null!, null!, token), ct)
            : direct.WriteAsync(ConfigurationParts.Alarms, (w, token) => write(async (changes, t) =>
            {
                await writer.WriteAsync(changes, w.Connection, w.Transaction, t).ConfigureAwait(false);
                await w.CommitAsync(t).ConfigureAwait(false);
            }, token), ct);
    }
}
