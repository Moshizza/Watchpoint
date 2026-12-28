using Watchpoint.Identity.Contracts;

namespace Watchpoint.History.Contracts;

/// <summary>Settings of the history module (spec HIS §13, section <c>History</c>).</summary>
public sealed record HistorySettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "History";

    /// <summary><c>History:BatchSize</c>: the most records one batch writes (1 to 10,000).</summary>
    public int BatchSize { get; init; } = 5000;

    /// <summary><c>History:LagWarning</c>: the lag after which a warning is raised.</summary>
    public TimeSpan LagWarning { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary><c>History:QueryTimeout</c>: the statement timeout of queries.</summary>
    public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary><c>History:WebQueryTimeout</c>: the same for a request of the web client, never longer than <see cref="QueryTimeout"/>.</summary>
    public TimeSpan WebQueryTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets how long a batch waits for more records before it is written (1 s).</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the first delay after a failed write; doubled up to <see cref="RetryDelayMax"/>.</summary>
    public TimeSpan RetryDelayMin { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the longest delay between two attempts.</summary>
    public TimeSpan RetryDelayMax { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets how long a policy override is cached.</summary>
    public TimeSpan PolicyOverrideRefresh { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets the most (device, path) keys kept in the last-stored cache.</summary>
    public int LastStoredCacheSize { get; init; } = 500_000;

    /// <summary>Gets how often history says up to when it has recorded (spec HIS §5.1); shortened in tests.</summary>
    public TimeSpan RecordedInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how long changes of the registry are collected before the devices are compared with it (spec HIS §5.1).</summary>
    public TimeSpan RegistryCompareDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets the pause in recording that is no gap: a few intervals, and longer than another node takes to go on (spec CLU §5).</summary>
    public TimeSpan RecordedTolerance => RecordedInterval * 5;

    /// <summary>Gets how often the partitions are topped up when the provider has no TimescaleDB.</summary>
    public TimeSpan SchemaMaintenanceInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>Gets how often retention is (re)applied: a daily job (spec HIS §8); shortened in tests.</summary>
    public TimeSpan RetentionInterval { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Gets how often the privacy purge looks for days past the personal data retention (spec HIS §12); shortened in tests.</summary>
    public TimeSpan PrivacyInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Gets the longest rest of the privacy purge between two days; it rests as long as the day before took.</summary>
    public TimeSpan PrivacyRestMax { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary><c>History:Archive:Enabled</c> and <c>History:Archive:Path</c>: the folder of the archive (spec HIS §11); null without one.</summary>
    public string? ArchivePath { get; init; }

    /// <summary>Gets how often the archive looks for rows past their limit; shortened in tests.</summary>
    public TimeSpan ArchiveInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Gets how long a node without an archive waits for another one that archived and is not seen any more, before retention drops rows again.</summary>
    public TimeSpan ArchiveKeep { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Gets the id of this node.</summary>
    public Guid NodeId { get; init; }

    /// <summary>Gets the number of rows the archive reads and writes at once.</summary>
    public int ArchiveBatchSize { get; init; } = 20_000;

    /// <summary>Gets how often the fallback aggregate jobs tick without TimescaleDB (spec HIS §10: 15 min for the hourly aggregates); shortened in tests.</summary>
    public TimeSpan AggregateRefreshInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The statement timeout for who asks; background work has nobody and gets <see cref="QueryTimeout"/>.</summary>
    /// <param name="client">The kind of the session that asks (from its token, never from the request).</param>
    /// <returns>The timeout.</returns>
    internal TimeSpan TimeoutFor(ClientKind? client) => client == ClientKind.Web && WebQueryTimeout < QueryTimeout ? WebQueryTimeout : QueryTimeout;
}
