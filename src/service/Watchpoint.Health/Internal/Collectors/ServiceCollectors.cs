using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Storage.Contracts;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>Integrations (HLT §5): each connection and host; Faulted is an error, Degraded or Reconnecting for more than 5 min a warning.</summary>
internal sealed class IntegrationsCollector(IIntegrationHealthSource? source) : IHealthCollector
{
    internal static readonly TimeSpan DegradedGrace = TimeSpan.FromMinutes(5);

    /// <summary>How long after its last lost report a connection stays a warning.</summary>
    internal static readonly TimeSpan LostShown = TimeSpan.FromHours(1);

    public string Name => "Integrations";

    public string Category => HealthCategories.Integrations;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var readings = new List<HealthReading>();
        foreach (var c in source.Connections())
        {
            var status = Status(c.State, c.Since, at);
            var lost = c.LastLostAt is { } last && at - last < LostShown;
            if (status == HealthStatus.Ok && (lost || c.Flooding || c.Silent))
            {
                status = HealthStatus.Warning;
            }

            // A connection that is down says that first.
            var message = lost && status != HealthStatus.Error ? Texts.Says("connectionReportsLost", ("count", c.LostReports), ("last", c.LastLostAt))
                : c.Flooding && status != HealthStatus.Error ? Texts.Says("connectionFlooding")
                : c.Silent ? Texts.Says("connectionSilent")
                : status != HealthStatus.Ok ? Texts.Says("connectionState", ("state", Camel(c.State)), ("reason", c.Reason), ("since", c.Since))
                : null;
            readings.Add(new($"connection.{c.Id:N}", Category, Texts.Item("connection", ("name", c.Name)), [], status, message, "health.integrations.connection",
                HealthScope.Roaming, Undecided: status == HealthStatus.Ok && c.State is (IntegrationState.Reconnecting or IntegrationState.Stopped)));
        }

        foreach (var h in source.Hosts())
        {
            var status = Status(h.State, h.Since, at);
            readings.Add(new($"host.{h.Id:N}", Category, Texts.Item("host", ("name", h.Name)), [new MetricReading(HostRestarts, h.Restarts, null)], status,
                status != HealthStatus.Ok ? Texts.Says("hostState", ("state", Camel(h.State)), ("since", h.Since)) : null, "health.integrations.host",
                h.Remote ? HealthScope.Roaming : null));
        }

        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(readings);
    }

    private static HealthStatus Status(IntegrationState state, DateTimeOffset since, DateTimeOffset at) => state switch
    {
        IntegrationState.Faulted => HealthStatus.Error,
        IntegrationState.Degraded or IntegrationState.Reconnecting when at - since > DegradedGrace => HealthStatus.Warning,
        _ => HealthStatus.Ok,
    };

    private static string Camel(IntegrationState state) => string.Concat(char.ToLowerInvariant(state.ToString()[0]), state.ToString()[1..]);
}

/// <summary>Links to other sites (HLT §5, FED §5): not connected for more than 5 min, or a clock that differs by 30 s, is a warning.</summary>
internal sealed class FederationCollector(IFederationHealthSource? source) : IHealthCollector
{
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(30);

    public string Name => "Federation";

    public string Category => HealthCategories.Integrations;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => source is null
        ? []
        : [.. (await source.LinksAsync(ct).ConfigureAwait(false)).Select(l =>
        {
            var down = !l.Connected;
            var clock = l.Connected && l.ClockDifference is { } difference && difference.Duration() >= ClockTolerance;
            // What a link is called in its errors: the last part of the code.
            var message = down ? Texts.Says("federationLinkDown", ("reason", l.Reason?[(l.Reason.LastIndexOf('.') + 1)..]), ("since", l.Since))
                : clock ? Texts.Says("federationLinkClock", ("seconds", (long)l.ClockDifference!.Value.Duration().TotalSeconds))
                : null;
            return new HealthReading($"federation.{l.Id:N}", Category, Texts.Item("federationLink", ("name", l.Name)), [],
                (down && at - l.Since > Grace) || clock ? HealthStatus.Warning : HealthStatus.Ok, message, "health.federation.link");
        })];
}

/// <summary>Video (HLT §5): media gateways; a gateway down is an error.</summary>
internal sealed class VideoCollector(IVideoHealthSource? source) : IHealthCollector
{
    public string Name => "Video";

    public string Category => HealthCategories.Video;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        var gateways = source is null ? [] : await source.GatewaysAsync(ct).ConfigureAwait(false);
        return [.. gateways.Select(g => new HealthReading($"gateway.{g.Id:N}", Category, Texts.Item("gateway", ("name", g.Name)),
            [
                new MetricReading(VideoStreams, g.Streams, null),
                new MetricReading(VideoWebRtcFailures, Math.Round((decimal)g.WebRtcFailuresPerHour, 1), "/h"),
                new MetricReading(VideoCpu, Math.Round((decimal)g.CpuPercent, 1), "%"),
                new MetricReading(VideoForcedRestarts, g.ForcedRestarts, null),
            ],
            g.Up ? HealthStatus.Ok : HealthStatus.Error, g.Up ? null : Texts.Says("gatewayDown"), "health.video.gateway"))];
    }
}

/// <summary>Scripts (HLT §5): the script host, suspended scripts (warning), limit breaches.</summary>
internal sealed class ScriptsCollector(IScriptHostHealthSource? source) : IHealthCollector
{
    public string Name => "Scripts";

    public string Category => HealthCategories.Scripts;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var s = source.Sample();
        IReadOnlyList<HealthReading> readings =
        [
            new("scripts.host", Category, Texts.Item("scriptHost"),
                [new MetricReading(ScriptsSuspended, s.Suspended, null), new MetricReading(ScriptsLimitBreaches, Math.Round((decimal)s.LimitBreachesPerHour, 1), "/h")],
                s.Up ? HealthStatus.Ok : HealthStatus.Error, s.Up ? null : Texts.Says("scriptHostDown"), "health.scripts"),
        ];
        return ValueTask.FromResult(readings);
    }
}

/// <summary>PDF documents of reports (HLT §5): nothing when they are not installed, a warning when their browser does not start.</summary>
internal sealed class PdfCollector(HealthNode node, IPdfHealthSource? source) : IHealthCollector
{
    public string Name => "Pdf";

    public string Category => HealthCategories.Node;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        IReadOnlyList<HealthReading> readings = source?.Sample() is { Installed: true } pdf
            ?
            [
                new($"node.{node.Id:N}.pdf", Category, Texts.Item("pdf", ("node", node.Name)), [], pdf.Problem is null ? HealthStatus.Ok : HealthStatus.Warning,
                    pdf.Problem is null ? null : Texts.Says(pdf.Problem == "sandbox" ? "pdfSandbox" : "pdfNotStarted")),
            ]
            : [];
        return ValueTask.FromResult(readings);
    }
}

/// <summary>The folders reports are written to (HLT §5): a warning for one that does not work.</summary>
internal sealed class ExportFolderCollector(HealthNode node, IExportFolderHealthSource? source) : IHealthCollector
{
    public string Name => "ExportFolders";

    public string Category => HealthCategories.Node;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        [.. (source?.Sample() ?? []).Select(f => new HealthReading($"node.{node.Id:N}.export.{f.Name}", Category, Texts.Item("exportFolder", ("folder", f.Name), ("node", node.Name)), [],
            f.Problem is null ? HealthStatus.Ok : HealthStatus.Warning, f.Problem switch
            {
                null => null,
                "folder_not_allowed" => Texts.Says("exportNotInSettings"),
                "folder_missing" => Texts.Says("exportMissing"),
                "not_writable" => Texts.Says("exportNotWritable"),
                "full" => Texts.Says("exportFull"),
                "too_slow" => Texts.Says("exportSlow"),
                _ => Texts.Says("exportFailed"),
            }))]);
}

/// <summary>Files (HLT §5): usage and quota per category, integrity issues (error), replication backlog.</summary>
internal sealed class FilesCollector(IFilesHealthSource? source) : IHealthCollector
{
    public string Name => "Files";

    public string Category => HealthCategories.Files;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(ct).ConfigureAwait(false);
        var readings = s.Categories.Select(c => new HealthReading($"files.{c.Category}", Category, Texts.Item("fileCategory", ("category", c.Category)),
        [
            new MetricReading(FilesUsageBytes, c.UsedBytes, "B"),
            .. c.QuotaBytes is > 0 and var quota ? [new MetricReading(FilesQuota, Math.Round(100m * c.UsedBytes / quota, 1), "%")] : Array.Empty<MetricReading>(),
        ])).ToList();
        if (s.Problem is { } problem)
        {
            readings.Add(new("files.store", Category, Texts.Item("fileStore"), [], HealthStatus.Error, Texts.Says(problem), "health.files.integrity"));
        }

        readings.Add(new("files.integrity", Category, Texts.Item("fileIntegrity"),
            [new MetricReading(FilesIntegrityIssues, s.IntegrityIssues, null), new MetricReading(FilesReplicationBacklog, s.ReplicationBacklog, null)], HelpKey: "health.files.integrity"));
        if (s.CopiesAlone is { } alone)
        {
            readings.Add(new("files.alone", Category, Texts.Item("filesAlone"), [], alone > 0 ? HealthStatus.Warning : HealthStatus.Ok,
                alone > 0 ? Texts.Says("filesAlone", ("count", alone)) : null, "health.files.integrity"));
        }

        if (s.CopiesLeftOut > 0)
        {
            readings.Add(new("files.large", Category, Texts.Item("filesLarge"), [], HealthStatus.Ok, Texts.Says("filesLarge", ("count", s.CopiesLeftOut)), "health.files.integrity"));
        }

        if (s.Unknown > 0)
        {
            readings.Add(new("files.unknown", Category, Texts.Item("filesUnknown"), [], HealthStatus.Warning,
                Texts.Says("filesUnknown", ("count", s.Unknown), ("until", s.UnknownUntil)), "health.files.integrity"));
        }

        // A node that is away removes them when it is back; a removed one never does.
        readings.AddRange(s.OpenPurges.Select(p => new HealthReading($"files.purges.{p.Id:N}", Category, Texts.Item("filesPurges", ("node", p.Node)), [],
            p.Removed ? HealthStatus.Warning : HealthStatus.Ok, Texts.Says(p.Removed ? "filesPurgesRemoved" : "filesPurgesWait", ("node", p.Node), ("count", p.Files)),
            "health.files.integrity")));
        return readings;
    }
}

/// <summary>The copies this node keeps of the site's files (HLT §5, FIL §8): a warning when it takes none.</summary>
internal sealed class FileCopiesCollector(HealthNode node, IFilesHealthSource? source) : IHealthCollector
{
    public string Name => "FileCopies";

    public string Category => HealthCategories.Files;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        var message = source?.Copies?.Problem is { } problem ? Texts.Says(problem) : null;
        IReadOnlyList<HealthReading> readings = source?.Copies is not null
            ?
            [
                new($"node.{node.Id:N}.fileCopies", Category, Texts.Item("fileCopies", ("node", node.Name)), [], message is null ? HealthStatus.Ok : HealthStatus.Warning,
                    message, "health.files.integrity"),
            ]
            : [];
        return ValueTask.FromResult(readings);
    }
}

/// <summary>Security (HLT §5): certificate expiry, audit chain status (a failure is an error), failed sign-ins.</summary>
internal sealed class SecurityCollector(HealthNode node, ISecurityHealthSource? source) : IHealthCollector
{
    private static readonly TimeSpan _auditLate = TimeSpan.FromMinutes(1);

    public string Name => "Security";

    public string Category => HealthCategories.Security;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(ct).ConfigureAwait(false);
        var readings = s.Certificates.Select(c => new HealthReading(c.OfNode ? $"certificate.{c.Name}.{node.Id:N}" : $"certificate.{c.Name}", Category,
            Texts.Item("certificate", ("name", c.OfNode ? $"{c.Title ?? c.Name} ({node.Name})" : c.Title ?? c.Name), ("subject", c.Subject)),
            c.NotAfter is { } end ? [new MetricReading(CertificateDaysLeft, Math.Floor((decimal)(end - at).TotalDays), "days")] : [],
            c.NotAfter is null ? HealthStatus.Unknown : null, HelpKey: "health.security.certificate",
            Scope: c.OfNode ? HealthScope.Node : null)).ToList();
        readings.Add(new("security.audit", Category, Texts.Item("auditChain"), [],
            s.AuditChainValid switch { false => HealthStatus.Error, true => HealthStatus.Ok, null => HealthStatus.Unknown },
            s.AuditChainValid == false ? Texts.Says("auditChainBroken") : null, "health.security.audit"));
        if (s.AuditBacklog is { } backlog)
        {
            var (status, message) = Judge(backlog, at);
            readings.Add(new($"security.auditBacklog.{node.Id:N}", Category, Texts.Item("auditBacklog", ("node", node.Name)), [], status, message, "health.security.audit",
                Scope: HealthScope.Node));
        }

        // Each node counts what it refused itself: its own item.
        if (s.FailedSignInsPerHour is { } failed)
        {
            readings.Add(new($"security.signIns.{node.Id:N}", Category, Texts.Item("failedSignIns", ("node", node.Name)),
                [new MetricReading(FailedSignIns, Math.Round((decimal)failed, 1), "/h")], Scope: HealthScope.Node));
        }

        return readings;
    }

    /// <summary>Lost records are gone; records that wait for a minute, or in a file, are late.</summary>
    private static (HealthStatus Status, Message? Message) Judge(AuditBacklogSample backlog, DateTimeOffset at) =>
        backlog.Lost > 0 ? (HealthStatus.Error, Texts.Says("auditLost", ("count", backlog.Lost)))
            : backlog.Since is { } since && at - since >= _auditLate ? (HealthStatus.Warning, Texts.Says("auditWaiting", ("count", backlog.Waiting), ("since", since)))
            : backlog.InFiles > 0 ? (HealthStatus.Warning, Texts.Says("auditInFiles", ("count", backlog.InFiles)))
            : (HealthStatus.Ok, null);
}

/// <summary>Licence (HLT §5): grace is a warning, restricted an error; usage per quota.</summary>
internal sealed class LicenceCollector(ILicenceHealthSource? source) : IHealthCollector
{
    public string Name => "Licence";

    public string Category => HealthCategories.Licence;

    public HealthScope Scope => HealthScope.Site;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var s = source.Sample();
        var status = s.State switch { LicenceHealthState.Grace or LicenceHealthState.TrialEnding or LicenceHealthState.TermEnding or LicenceHealthState.Unverifiable or LicenceHealthState.Unknown => HealthStatus.Warning, LicenceHealthState.Restricted or LicenceHealthState.Tampered => HealthStatus.Error, _ => HealthStatus.Ok };
        IReadOnlyList<HealthReading> readings =
        [
            new("licence", Category, Texts.Item("licence"),
                [.. s.Quotas.Select(q => new MetricReading($"{LicenceUsage}.{q.Quota}", q.Limit > 0 ? Math.Round(100m * q.Used / q.Limit, 1) : 0m, "%"))],
                status,
                s.State switch
                {
                    LicenceHealthState.Grace => Texts.Says("licenceGrace", ("until", s.GraceUntil)),
                    LicenceHealthState.Restricted => Texts.Says("licenceRestricted"),
                    LicenceHealthState.Unverifiable => Texts.Says("licenceUnverifiable", ("until", s.GraceUntil)),
                    LicenceHealthState.Unknown => Texts.Says("licenceUnknown", ("until", s.GraceUntil)),
                    LicenceHealthState.TrialEnding => Texts.Says("licenceTrialEnding", ("until", s.GraceUntil)),
                    LicenceHealthState.TermEnding or LicenceHealthState.TermAnnounced => Texts.Says("licenceTermEnding", ("until", s.GraceUntil)),
                    LicenceHealthState.Tampered => Texts.Says("licenceTampered", ("until", s.GraceUntil)),
                    _ => null,
                },
                "health.licence"),
        ];
        return ValueTask.FromResult(readings);
    }
}

/// <summary>Backups (HLT §5): age of the last successful backup (26 h / 72 h), its size; never backed up is an error.</summary>
internal sealed class BackupsCollector(IBackupHealthSource? source) : IHealthCollector
{
    public string Name => "Backups";

    public string Category => HealthCategories.Backups;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(ct).ConfigureAwait(false);
        if (s.LastSuccess is not { } last)
        {
            return [new("backups.last", Category, Texts.Item("backup"), [], HealthStatus.Error, Texts.Says("backupNever"), "health.backups")];
        }

        return
        [
            new("backups.last", Category, Texts.Item("backup"),
            [
                new MetricReading(BackupAge, Math.Round((decimal)(at - last).TotalHours, 1), "h"),
                .. s.SizeBytes is { } size ? [new MetricReading(BackupSizeBytes, size, "B")] : Array.Empty<MetricReading>(),
            ], HelpKey: "health.backups"),
        ];
    }
}

/// <summary>
/// Configuration (HLT §5): alarm rules and grants whose calendar does not exist. An error: a rule may not run and a grant does not
/// apply. The item says how many, not which: who may see them is a matter of their own permissions (log 2356 names them). In a cluster,
/// also what this node could not read again after another node changed it (STO §7.4): it goes on with an older state. And a node whose database
/// belongs to another site (REG §4 R1): it never becomes ready.
/// </summary>
internal sealed class ConfigurationCollector(HealthNode node, ICalendarHealthSource? source, IConfigurationRevisions? revisions, ISiteHealthSource? site = null) : IHealthCollector
{
    public string Name => "Configuration";

    public string Category => HealthCategories.Configuration;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        var readings = new List<HealthReading>();
        if (revisions is { HasOtherNodes: true })
        {
            var behind = revisions.Behind.Count;
            readings.Add(new($"configuration.current.{node.Id:N}", Category, Texts.Item("configurationNode", ("node", node.Name)), [],
                behind > 0 ? HealthStatus.Error : HealthStatus.Ok, behind > 0 ? Texts.Says("configurationBehind", ("parts", behind)) : null,
                "health.configuration.current", HealthScope.Node));
        }

        if (site?.Sample() is { } other)
        {
            readings.Add(new($"configuration.site.{node.Id:N}", Category, Texts.Item("configurationSite", ("node", node.Name)), [], HealthStatus.Error,
                Texts.Says("configurationOtherSite", ("database", other.OfDatabase.ToString("D")), ("node", other.OfNode.ToString("D"))), "health.configuration.site", HealthScope.Node));
        }

        if (source is not null)
        {
            var s = await source.SampleAsync(ct).ConfigureAwait(false);
            var faulty = s.Calendars.Count > 0;
            readings.Add(new("configuration.calendars", Category, Texts.Item("calendars"), [], faulty ? HealthStatus.Error : HealthStatus.Ok,
                faulty ? Texts.Says("calendarMissing", ("calendars", string.Join(", ", s.Calendars)), ("rules", s.AlarmRules), ("grants", s.Grants)) : null,
                "health.configuration.calendars"));
        }

        return readings;
    }
}

/// <summary>Notifications (HLT §5): messages about alarms that reached nobody in the last 24 hours are a warning.</summary>
internal sealed class NotificationsCollector(INotificationHealthSource? source) : IHealthCollector
{
    public static readonly TimeSpan Period = TimeSpan.FromHours(24);

    /// <summary>Percent; below about -101 dBm.</summary>
    private const int WeakSignal = 20;

    public string Name => "Notifications";

    public string Category => HealthCategories.Notifications;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(at - Period, ct).ConfigureAwait(false);
        return
        [
            new("notifications.unreached", Category, Texts.Item("notificationsUnreached"), [], s.Unreached > 0 ? HealthStatus.Warning : HealthStatus.Ok,
                s.Unreached > 0 ? Texts.Says("notificationsUnreached", ("count", s.Unreached), ("latest", s.Latest)) : null, "health.notifications.unreached"),
            new("notifications.rosters", Category, Texts.Item("notificationsRosters"), [], s.RostersWithoutFallback.Count > 0 ? HealthStatus.Error : HealthStatus.Ok,
                s.RostersWithoutFallback.Count > 0 ? Texts.Says("rosterWithoutFallback", ("rosters", string.Join(", ", s.RostersWithoutFallback))) : null, "health.notifications"),
            Quotas(s.Quotas ?? new NotificationQuotaSample(0, 0, [])),
            .. (s.Modems ?? []).Select(Modem),
        ];
    }

    /// <summary>One item for a modem: red when it cannot send, a warning when the signal is so weak that it soon may not.</summary>
    private HealthReading Modem(NotificationModemSample m)
    {
        var (status, message) = m switch
        {
            { Status: not "ready" } => (HealthStatus.Error, Texts.Says("notificationsModem", ("channel", m.Channel), ("status", m.Status))),
            { Signal: < WeakSignal } => (HealthStatus.Warning, Texts.Says("notificationsModemWeak", ("channel", m.Channel), ("signal", m.Signal))),
            _ => (HealthStatus.Ok, null),
        };
        return new("notifications.modem." + m.Channel, Category, Texts.Item("notificationsModem"), m.Signal is { } signal ? [new MetricReading("notifications.modem.signal", signal, "%")] : [],
            status, message, "health.notifications");
    }

    private HealthReading Quotas(NotificationQuotaSample q)
    {
        var (status, message) = q switch
        {
            { Refused: > 0 } => (HealthStatus.Error, Texts.Says("notificationsQuotaRefused", ("count", q.Refused))),
            { Exceeded.Count: > 0 } => (HealthStatus.Warning, Texts.Says("notificationsQuotaExceeded", ("channels", string.Join(", ", q.Exceeded)))),
            { Waiting: > 0 } => (HealthStatus.Warning, Texts.Says("notificationsQuotaWaiting", ("count", q.Waiting))),
            _ => (HealthStatus.Ok, null),
        };
        return new("notifications.quotas", Category, Texts.Item("notificationsQuotas"), [], status, message, "health.notifications");
    }
}

/// <summary>Notifications (HLT §5): how far the alarm records are read for messages; a warning above one minute. The node that reads reports it.</summary>
internal sealed class AlarmNotifierCollector(IAlarmNotifierHealthSource? source) : IHealthCollector
{
    public static readonly TimeSpan Late = TimeSpan.FromMinutes(1);

    public string Name => "Alarm notifications";

    public string Category => HealthCategories.Notifications;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source?.Behind is not { } behind)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var late = behind > Late;
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        [
            new("notifications.alarms", Category, Texts.Item("notificationsAlarms"), [], late ? HealthStatus.Warning : HealthStatus.Ok,
                late ? Texts.Says("notificationsLate", ("since", at - behind)) : null, "health.notifications", HealthScope.Roaming),
        ]);
    }
}

/// <summary>
/// Automations (HLT §5, AUT §11): those that are on and cannot run are an error, those for safety that lost their priority a warning. The item says how many; which
/// ones is in the log (2930, 2912) and in the list of the automations, for who may see them.
/// </summary>
internal sealed class AutomationsCollector(IAutomationHealthSource? source) : IHealthCollector
{
    public string Name => "Automations";

    public string Category => HealthCategories.Configuration;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source?.Sample() is not { } s)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var (status, message) = s switch
        {
            { CannotRun: > 0 } => (HealthStatus.Error, Texts.Says("automationsCannotRun", ("count", s.CannotRun))),
            { NotFirst: > 0 } => (HealthStatus.Warning, Texts.Says("automationsNotFirst", ("count", s.NotFirst))),
            _ => (HealthStatus.Ok, null),
        };
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>([new("configuration.automations", Category, Texts.Item("automations"), [], status, message)]);
    }
}
