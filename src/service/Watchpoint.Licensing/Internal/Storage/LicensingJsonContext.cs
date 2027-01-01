using System.Text.Json.Serialization;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Storage;

/// <summary>
/// Source-generated metadata for the small local files/records the licensing module persists (spec K §9.1:
/// reflection-based serialisation is disabled in the host).
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostIdFile))]
[JsonSerializable(typeof(ClockGuardFileRecord))]
[JsonSerializable(typeof(List<PersistedIssue>))]
[JsonSerializable(typeof(StoredStatus))]
[JsonSerializable(typeof(TrialFileRecord))]
[JsonSerializable(typeof(SiteRecord))]
[JsonSerializable(typeof(NodeRecord))]
[JsonSerializable(typeof(SignedText))]
[JsonSerializable(typeof(LicenceWarningSettings))]
internal sealed partial class LicensingJsonContext : JsonSerializerContext;
