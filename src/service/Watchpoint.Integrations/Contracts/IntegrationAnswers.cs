using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents.Library;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>A text to translate, with its arguments as texts.</summary>
internal sealed record MessageDto(string Key, IReadOnlyDictionary<string, string?> Args)
{
    public static MessageDto? OrNull(Message? message) => message is null ? null : Of(message);

    public static MessageDto Of(Message message) =>
        new(message.Key, message.Args.ToDictionary(a => a.Key, a => Convert.ToString(a.Value, CultureInfo.InvariantCulture), StringComparer.Ordinal));
}

/// <summary>A connection with its status. <c>secrets</c>: the secrets that are set, each as <c>set</c>: never a value, never a secret id. <c>describeInterval</c>: an ISO 8601 duration.</summary>
internal sealed record ConnectionDto(Guid Id, LocalizedName Name, string PackageId, string PackageVersion, string? UpdateAvailable, bool Upgrading, bool Deleting, string ServerType, JsonElement Settings,
    IReadOnlyDictionary<string, string> Secrets, Guid LocationId, HostMode HostMode, Guid? HostId, bool Enabled, bool AutoImport, string DescribeInterval,
    DateTimeOffset? ProtocolTraceUntil, long Version, ConnectionStatusDto Status)
{
    public static ConnectionDto Of(Connection c, ConnectionStatus status) => new(c.Id.Value, c.Name, c.PackageId.Value, c.PackageVersion.ToString(), status.UpdateAvailable?.ToString(),
        status.Upgrading, status.Deleting, c.ServerType, c.Settings, c.Secrets.Keys.Order(StringComparer.Ordinal).ToDictionary(k => k, _ => "set", StringComparer.Ordinal), c.LocationId.Value, c.HostMode,
        c.HostId?.Value, c.Enabled, c.AutoImport, XmlConvert.ToString(c.DescribeInterval), c.ProtocolTraceUntil, c.Version, ConnectionStatusDto.Of(status));
}

/// <summary>What a deletion of the connection takes with it, and what names something of that.</summary>
internal sealed record ConnectionDeletionDto(int Servers, int Devices, ConnectionUsesDto Uses);

/// <summary>What names the servers and devices: all in number, those the caller may see by name, and how many more there are.</summary>
internal sealed record ConnectionUsesDto(int Count, IReadOnlyList<ConnectionUse> References, int More);

/// <summary>The status of a connection.</summary>
internal sealed record ConnectionStatusDto(ConnectionState State, MessageDto? Reason, DateTimeOffset Since, int RestartCount, DateTimeOffset? LastConnectedAt, ConnectionCounters Counters,
    ConnectionInventoryDto? Inventory)
{
    public static ConnectionStatusDto Of(ConnectionStatus s) => new(s.State, MessageDto.OrNull(s.Reason), s.Since, s.RestartCount, s.LastConnectedAt, s.Counters,
        s.Inventory is { } i ? ConnectionInventoryDto.Of(i) : null);
}

/// <summary>The inventory being read or taken over, why the last one failed, and what the registry refused; absent when there is none of it.</summary>
internal sealed record ConnectionInventoryDto(InventoryRunDto? Run, InventoryFailureDto? Failure, InventoryLeftOutDto? LeftOut)
{
    public static ConnectionInventoryDto Of(ConnectionInventory i) => new(
        i.Run is { } run ? new(run.Since, run.Progress is { } p ? new(p.Devices, p.DevicesTotal, p.Links, p.LinksTotal) : null) : null,
        i.Failure is { } f ? new(f.At, MessageDto.Of(f.Reason)) : null,
        i.LeftOut is { } l ? new(l.Refused, l.Dependent, [.. l.First.Select(r => new InventoryRefusalDto(r.NativeId, r.Name, MessageDto.Of(new Message(r.Reason.MessageKey, r.Reason.Args))))]) : null);
}

/// <summary>An inventory under way; no progress while the connector still reads it.</summary>
internal sealed record InventoryRunDto(DateTimeOffset Since, InventoryProgressDto? Progress);

/// <summary>How many of the reported devices and links are done.</summary>
internal sealed record InventoryProgressDto(int Devices, int DevicesTotal, int Links, int LinksTotal);

/// <summary>What the registry refused, what was left out because it hangs on that, and the first refused ones.</summary>
internal sealed record InventoryLeftOutDto(int Refused, int Dependent, IReadOnlyList<InventoryRefusalDto> First);

/// <summary>A server, device or link that the registry refused, and why.</summary>
internal sealed record InventoryRefusalDto(string NativeId, string Name, MessageDto Reason);

/// <summary>Why an inventory was not taken over, or only in part.</summary>
internal sealed record InventoryFailureDto(DateTimeOffset At, MessageDto Reason);

/// <summary>A change of a connection's state.</summary>
internal sealed record ConnectionEventDto(DateTimeOffset At, ConnectionState State, MessageDto? Reason)
{
    public static ConnectionEventDto Of(ConnectionEvent e) => new(e.At, e.State, MessageDto.OrNull(e.Reason));
}

/// <summary>What a test of settings found.</summary>
internal sealed record ConnectionTestDto(bool Success, FailureCategory? Failure, MessageDto? Message, ServerIdentityDto? Identity);

/// <summary>What the other system says it is.</summary>
internal sealed record ServerIdentityDto(string? Model, string? Version, string? Serial)
{
    public static ServerIdentityDto? OrNull(ServerIdentity? i) => i is null ? null : new(i.Model, i.Version, i.Serial);
}

/// <summary>The settings a connection would have after an upgrade.</summary>
internal sealed record UpgradePreviewDto(string FromVersion, string ToVersion, JsonElement Settings);

/// <summary>An upgrade of a connection.</summary>
internal sealed record ConnectionUpgradeDto(Guid ConnectionId, string FromVersion, string ToVersion, UpgradePhase Phase, MessageDto? Reason, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    bool InstanceAbandoned, DateTimeOffset? EventsMissingSince)
{
    public static ConnectionUpgradeDto Of(ConnectionUpgrade u) => new(u.Connection.Value, u.FromVersion.ToString(), u.ToVersion.ToString(), u.Phase, MessageDto.OrNull(u.Reason), u.StartedAt,
        u.FinishedAt, u.InstanceAbandoned, u.EventsMissingSince);
}

/// <summary>A bulk upgrade, or a requested upgrade. <c>changes</c>: what it would still change; only in the answer for one batch.</summary>
internal sealed record UpgradeBatchDto(Guid Id, string ToVersion, UpgradeBatchStatus Status, IReadOnlyList<UpgradeBatchItemDto> Items, Guid RequestedBy, string? RequestedByName,
    DateTimeOffset RequestedAt, Guid? ApprovedBy, DateTimeOffset? ExpiresAt, Guid? StoppedAt, MessageDto? Reason, DateTimeOffset? NextAt, DateTimeOffset? FinishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<UpgradeChangeDto>? Changes)
{
    public static UpgradeBatchDto Of(UpgradeBatch b) => Of(b, null, null);

    public static UpgradeBatchDto Of(UpgradeBatch b, IReadOnlyList<UpgradeChange>? changes, string? requestedByName) => new(b.Id, b.ToVersion.ToString(), b.Status,
        [.. b.Items.Select(i => new UpgradeBatchItemDto(i.Connection.Value, i.Status))], b.RequestedBy.Value, requestedByName, b.RequestedAt, b.ApprovedBy?.Value, b.ExpiresAt,
        b.StoppedAt?.Value, MessageDto.OrNull(b.Reason), b.NextAt, b.FinishedAt,
        changes?.Select(c => new UpgradeChangeDto(c.Connection.Value, c.Name, c.PackageId, c.ServerType, c.Current, c.Next, c.Problem, c.NewSecrets, c.ChangedSinceRequest)).ToList());
}

/// <summary>A connection of a bulk upgrade.</summary>
internal sealed record UpgradeBatchItemDto(Guid ConnectionId, UpgradeItemStatus Status);

/// <summary>What an upgrade would change on a connection.</summary>
internal sealed record UpgradeChangeDto(Guid ConnectionId, LocalizedName Name, string PackageId, string ServerType, JsonElement Current, JsonElement? Next, string? Problem,
    IReadOnlyList<string> NewSecrets, bool ChangedSinceRequest);

/// <summary>What a new comparison with the other system changed.</summary>
internal sealed record ReconciliationDto(int Unchanged, int Updated, int Orphaned, int Restored, int NewDiscovered, int Imported, IReadOnlyList<ReconcileWarningDto> Warnings)
{
    public static ReconciliationDto Of(ReconciliationResult r) =>
        new(r.Unchanged, r.Updated, r.Orphaned, r.Restored, r.NewDiscovered, r.Imported, [.. r.Warnings.Select(w => new ReconcileWarningDto(w.Code, w.NativeId))]);
}

/// <summary>A warning of a comparison.</summary>
internal sealed record ReconcileWarningDto(string Code, string NativeId);

/// <summary>What a running connector says of itself, and what it can be asked to do.</summary>
internal sealed record DiagnosticsDto(IReadOnlyList<DiagnosticItemDto> Items, IReadOnlyList<DiagnosticActionDto> Actions)
{
    public static DiagnosticsDto Of(IReadOnlyList<DiagnosticItem> items, IReadOnlyList<ConnectorDiagnosticAction> actions, string package) => new(
        [.. items.Select(i => new DiagnosticItemDto(i.Id, MessageDto.Of(i.Label.ToMessage(package)), i.Value, i.Level))],
        [.. actions.Select(a => new DiagnosticActionDto(a.Id, a.Parameters, a.WritesToDevice))]);
}

/// <summary>A diagnostic value.</summary>
internal sealed record DiagnosticItemDto(string Id, MessageDto Label, WpValue Value, DiagnosticLevel Level);

/// <summary>A diagnostic action. <c>parameters</c>: the schema of its parameters.</summary>
internal sealed record DiagnosticActionDto(string Id, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Parameters, bool WritesToDevice);

/// <summary>What a diagnostic action answered.</summary>
internal sealed record DiagnosticAnswerDto(MessageDto Message);

/// <summary>The result of a discovery job.</summary>
internal sealed record InventoryDto(bool IsComplete, IReadOnlyList<InventoryServerDto> Servers, IReadOnlyList<InventoryDeviceDto> Devices)
{
    public static InventoryDto Of(InventorySnapshot s) => new(s.IsComplete,
        [.. s.Servers.Select(i => new InventoryServerDto(i.NativeId, i.TypeId, i.TypeVersion, i.VendorName))],
        [.. s.Devices.Select(i => new InventoryDeviceDto(i.NativeId, i.ServerNativeId, i.ParentNativeId, i.TypeId, i.TypeVersion, i.VendorName))]);
}

/// <summary>A discovered server.</summary>
internal sealed record InventoryServerDto(string NativeId, string TypeId, string TypeVersion, string VendorName);

/// <summary>A discovered device.</summary>
internal sealed record InventoryDeviceDto(string NativeId, string ServerNativeId, string? ParentNativeId, string TypeId, string TypeVersion, string VendorName);

/// <summary>An integration host. The last four are of a remote host; null for one of this node.</summary>
internal sealed record HostDto(Guid Id, HostKind Kind, LocalizedName Name, HostState State, bool Enabled, string? HostVersion, string? Os, string? Arch, string? Machine, string? IsolationGroupKey,
    Guid? BackupHost, DateTimeOffset? LastSeen, int Restarts, IReadOnlyList<Guid> Connections, HostResourceStatus? Resources, long Version,
    string? Address, DateTimeOffset? UnavailableSince, long? BufferDropped, DateTimeOffset? CertificateNotAfter)
{
    public static HostDto Of(HostInfo h)
    {
        var remote = h.Kind == HostKind.Remote;
        return new(h.Id.Value, h.Kind, h.Name, h.State, h.Enabled, h.Version, h.Os, h.Arch, h.Machine, h.IsolationGroupKey, h.BackupHost?.Value, h.LastSeen, h.Restarts,
            [.. h.Connections.Select(c => c.Value)], h.Resources, h.RowVersion, remote ? h.Address : null, remote ? h.UnavailableSince : null, remote ? h.BufferDropped : null,
            remote ? h.CertificateNotAfter : null);
    }
}

/// <summary>Something that happened to an integration host. <c>exitCode</c>: of a crash. <c>stderrTail</c>: the last lines it wrote before a crash.</summary>
internal sealed record HostTimelineDto(DateTimeOffset At, string Kind, string Detail, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExitCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? StderrTail)
{
    public static HostTimelineDto Of(HostTimelineEntry e) => new(e.At, e.Kind, e.Detail, e.ExitCode, e.StderrTail.Count > 0 ? e.StderrTail : null);
}

/// <summary>A pairing code, shown once.</summary>
internal sealed record PairingCodeDto(string Code, Guid HostId, DateTimeOffset ExpiresAt);

/// <summary>What a paired host needs.</summary>
internal sealed record HostPairedDto(Guid HostId, string Certificate, string CaCertificate, IReadOnlyList<string> Addresses);

/// <summary>An integration package.</summary>
internal sealed record PackageDto(string Id, string Version, PackageState State, string Vendor, string Category, string Source, string? FilePath, IReadOnlyList<PackageConnectorDto> Connectors,
    LicenceRequirement Licence, IReadOnlyList<string> Platforms, string Isolation, IReadOnlyList<PackageProblemDto> Problems, bool SignedByDevelopmentKey, DateTimeOffset DiscoveredAt)
{
    public static PackageDto Of(PackageInfo p) => new(p.Id.Value, p.Version.ToString(), p.State, p.Vendor, p.Category, p.Source, p.FilePath,
        [.. p.Connectors.Select(c => new PackageConnectorDto(c.ServerType, c.Features, c.SupportedVendorVersions, c.HasLocator))], p.Licence, p.Platforms, p.Isolation,
        [.. p.Problems.Select(PackageProblemDto.Of)], p.SignedByDevelopmentKey, p.DiscoveredAt);
}

/// <summary>A package with the paths of its documentation.</summary>
internal sealed record PackageDetailsDto(string Id, string Version, PackageState State, string Vendor, string Category, string Source, string? FilePath,
    IReadOnlyList<PackageConnectorDto> Connectors, LicenceRequirement Licence, IReadOnlyList<string> Platforms, string Isolation, IReadOnlyList<PackageProblemDto> Problems,
    bool SignedByDevelopmentKey, DateTimeOffset DiscoveredAt, IReadOnlyList<string> Docs)
{
    public static PackageDetailsDto Of(PackageInfo package, IReadOnlyList<string> docs)
    {
        var p = PackageDto.Of(package);
        return new(p.Id, p.Version, p.State, p.Vendor, p.Category, p.Source, p.FilePath, p.Connectors, p.Licence, p.Platforms, p.Isolation, p.Problems, p.SignedByDevelopmentKey,
            p.DiscoveredAt, docs);
    }
}

/// <summary>A connector of a package.</summary>
internal sealed record PackageConnectorDto(string ServerType, IReadOnlyList<string> Features, string SupportedVendorVersions, bool HasLocator);

/// <summary>A problem of a package. <c>severity</c>: <c>error</c> or <c>warning</c>.</summary>
internal sealed record PackageProblemDto(string Severity, string Source, string Path, string Code, IReadOnlyDictionary<string, object?> Args)
{
    public static PackageProblemDto Of(DocumentProblem p) => new(p.Severity == ProblemSeverity.Error ? "error" : "warning", p.SourcePath, p.JsonPath, p.Code.Value, p.Args);
}

/// <summary>What a connection of a connector can be given. <c>settings</c>: the schema of the settings. <c>uiHints</c>: how to show them.</summary>
internal sealed record ConnectorSettingsDto(string ServerType, JsonElement Settings, IReadOnlyList<SecretFieldDto> Secrets, JsonElement? UiHints)
{
    public static ConnectorSettingsDto Of(ConnectionSettingsSchema s) =>
        new(s.ServerType, s.Settings, [.. s.Secrets.Select(f => new SecretFieldDto(f.Id, f.Kind, f.Required, f.Pattern ? true : null))], s.UiHints);
}

/// <summary>A secret of the settings. <c>pattern</c>: true when the id is a pattern; else it is not there.</summary>
internal sealed record SecretFieldDto(string Id, string Kind, bool Required, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Pattern);
