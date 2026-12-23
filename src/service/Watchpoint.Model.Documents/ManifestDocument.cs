using Watchpoint.Kernel.Ids;

namespace Watchpoint.Model.Documents;

public enum PackageIsolation { InProcessAllowed, IsolatedRecommended, IsolatedRequired }

public enum ManifestLicenceClass { Included, Standard, Advanced }

public sealed record ManifestLicenceDoc(ManifestLicenceClass Class, string? FeatureKey = null);

public sealed record SecretFieldDoc(string Id, string Kind, bool Required, bool Pattern = false);

public sealed record SecretsSchemaDoc(IReadOnlyList<SecretFieldDoc> Fields);

public sealed record ConnectorLimitsDoc(
    int? DevicesPerConnection = null,
    int? CommandsPerSecond = null,
    int? MaxConcurrency = null,
    TimeSpan? SilenceTimeout = null,
    int? MemoryLimitMb = null,
    string? CpuWeight = null);

/// <summary>An action a connector's <c>IDiagnostics.RunActionAsync</c> supports (SCM §5.3).</summary>
/// <param name="Id">The action id, unique in the connector.</param>
/// <param name="Parameters">The parameter schema of its arguments (SCM §4.4); <see langword="null"/> when it takes none.</param>
/// <param name="WritesToDevice">Whether running it changes a device (the UI asks for a confirmation).</param>
public sealed record DiagnosticActionDoc(string Id, ParameterSchema? Parameters = null, bool WritesToDevice = false);

public sealed record ConnectorDefinitionDoc(
    string Class,
    string ServerType,
    string SupportedVendorVersions,
    IReadOnlyList<string> Features,
    string? SettingsSchemaPath = null,
    ParameterSchema? InlineSettingsSchema = null,
    SecretsSchemaDoc? SecretsSchema = null,
    ConnectorLimitsDoc? Limits = null)
{
    /// <summary>Gets the diagnostic actions the connector declares; empty when the manifest has none.</summary>
    public IReadOnlyList<DiagnosticActionDoc> DiagnosticActions { get; init; } = [];
}

public sealed record PackagePrivacyDoc(IReadOnlyList<string>? PersonalData = null);

public sealed record PackageFileDoc(string Path, string Sha256);

public sealed record ManifestDocument(
    PackageId Id,
    SemVersion Version,
    string Vendor,
    Category Category,
    SemVersionRange Contract,
    SemVersion MinWatchpointVersion,
    IReadOnlyList<string> Platforms,
    bool NativeCode,
    PackageIsolation Isolation,
    ManifestLicenceDoc Licence,
    IReadOnlyList<ConnectorDefinitionDoc> Connectors,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> RuleTemplates,
    IReadOnlyList<PackageFileDoc> Files,
    string? Symbols = null,
    string? I18n = null,
    string? Docs = null,
    PackagePrivacyDoc? Privacy = null,
    IReadOnlyList<string>? Permissions = null,
    string? HostArchitecture = null);
