# K — Kernel (Shared Primitives)

| | |
|---|---|
| Spec id | K |
| Projects | `src/service/Watchpoint.Kernel`, `src/service/Watchpoint.Kernel.Testing` |
| Milestone | M0 |
| Tasks | T0.03 (§4–§7), T0.04 (§7–§11) |
| Design docs | [Architecture README §5](../README.md#5-coding-conventions--net), [API conventions §6](../README.md#6-conventions--api) |

## 1. Purpose and scope

The Kernel holds the small set of types **every** .NET project of Watchpoint uses:
identifiers, results and errors, time helpers, paging, JSON settings, translatable texts and
validation helpers. It has **no dependency** on any other Watchpoint project and only on
these packages: `NodaTime`, `Microsoft.Extensions.Logging.Abstractions` (`KernelLog`, §11),
`Microsoft.CodeAnalysis.PublicApiAnalyzers` (build-time only, public API snapshot, K-U-055),
`Microsoft.Extensions.TimeProvider.Testing` (testing project only).

Not in scope: logging setup (HST), persistence (STO), domain types of modules (each module).

## 2. Dependencies

| Uses | Used by |
|---|---|
| .NET BCL, NodaTime | Every service project, every connector project, `Watchpoint.Integration.Abstractions` |

Because connectors reference it through the integration contract, the Kernel's public API is
**versioned** like the contract: only additive changes within a major version.

## 3. Project layout

```
Watchpoint.Kernel/
├── Ids/
│   ├── IEntityId.cs            interface with static abstract members
│   ├── EntityIds.cs            all UUID-based id types (one record struct each)
│   ├── StringIds.cs            TypeId, CapabilityId, PackageId, PermissionCode, ErrorCode
│   └── EntityIdJsonConverter.cs
├── Results/
│   ├── Result.cs               Result and Result<T>
│   ├── Error.cs                Error, ErrorKind, FieldError
│   ├── CommonErrors.cs         catalogue of common.* errors
│   └── ResultExtensions.cs     Map, Bind, Ensure, Match, async variants
├── Cluster/
│   └── IWorkOwnership.cs       OwnedWork, WorkOwnershipChange, IWorkOwnership, SingleNodeWorkOwnership (§6.2)
├── Time/
│   ├── TimeProviderExtensions.cs
│   ├── SiteTimeZone.cs         NodaTime-based conversions; AmbiguityPolicy.cs
│   └── Iso8601DurationConverter.cs, UtcDateTimeOffsetConverter.cs
├── Shutdown/
│   └── OutlastingToken.cs, IOutsideWork.cs, DataFolderLock.cs   (§6.3)
├── Paging/
│   ├── PageRequest.cs, Page.cs, SortSpec.cs, SortField.cs
│   └── CursorCodec.cs, DecodedCursor.cs
├── Text/
│   ├── Message.cs              translatable message (key + args)
│   ├── ArgumentText.cs         an argument as text (§5.4)
│   ├── LocalizedName.cs        user content with optional translations
│   ├── SupportedCultures.cs
│   └── NameRules.cs
├── Json/
│   ├── WatchpointJson.cs       options factory and converters registration; JsonProfile.cs
│   └── KernelJsonContext.cs    source-generated metadata of Kernel types (LocalizedName)
├── Validation/
│   ├── ValidationBuilder.cs
│   ├── JsonPointer.cs          RFC 6901 pointer building and escaping
│   └── Guard.cs
├── Values/
│   ├── WpValue.cs, WpValueKind.cs, GeoPoint.cs, Quality.cs, Connectivity.cs
│   └── WpValueJsonConverter.cs (+ internal WpValueReader, CanonicalJson)
├── Security/
│   └── ServerCertificate.cs    the check of a server certificate under an own CA; the usual pin (§9.4)
├── PublicAPI.Shipped.txt, PublicAPI.Unshipped.txt   public API snapshot (PublicApiAnalyzers)
└── KernelLog.cs                event ids 1000–1099 (LoggerMessage source-generated)

Watchpoint.Kernel.Testing/
├── ResultAssertions.cs         Shouldly-style helpers: ShouldBeSuccess(), ShouldFailWith(code),
│                               ShouldHaveFieldError(path, code); throw ResultAssertionException
├── TestIds.cs                  deterministic id factory for tests (TestIds.Device(1), TestIds.Of<TId>(n))
└── TestTime.cs                 FakeTimeProvider at a fixed start instant
```

## 4. Identifiers

### 4.1 UUID-based ids

```csharp
public interface IEntityId<TSelf> : IEquatable<TSelf>, IComparable<TSelf>, ISpanFormattable
    where TSelf : struct, IEntityId<TSelf>
{
    Guid Value { get; }
    static abstract TSelf From(Guid value);          // no validation except != Guid.Empty
    static abstract TSelf New();                      // Guid.CreateVersion7()
    static abstract bool TryParse(string? s, out TSelf id);
    static abstract string Prefix { get; }            // used only in logs and debugging, e.g. "dev"
}

[JsonConverter(typeof(EntityIdJsonConverter<DeviceId>))]
public readonly record struct DeviceId : IEntityId<DeviceId>
{
    private DeviceId(Guid value) => Value = value;   // private: only From/New/TryParse create ids
    public Guid Value { get; }
    public static string Prefix => "dev";
    public static DeviceId New() => new(Guid.CreateVersion7());
    public static DeviceId From(Guid value);         // Guid.Empty → ArgumentException("Empty id")
    public override string ToString() => Value.ToString("D");   // lowercase, 36 chars
    // TryParse, CompareTo (by Value bytes — v7 sorts by time), comparison operators, TryFormat
}
```

Id types (all identical in shape; generated from one T4/source-generator template or
written by hand):

| Type | Prefix | Type | Prefix |
|---|---|---|---|
| `SiteId` | `site` | `AlarmId` | `alm` |
| `NodeId` | `node` | `AlarmRuleId` | `arule` |
| `ServerId` | `srv` | `ProcedureId` | `proc` |
| `DeviceId` | `dev` | `EventRecordId` | `evt` |
| `LocationId` | `loc` | `CommandId` | `cmd` |
| `TagId` | `tag` | `CalendarId` | `cal` |
| `TagFamilyId` | `tagf` | `SynopticId` | `syn` |
| `LinkId` | `lnk` | `AutomationId` | `auto` |
| `ConnectionId` | `conn` | `AutomationRunId` | `run` |
| `HostId` | `host` | `ScriptId` | `scr` |
| `UserId` | `usr` | `NotificationId` | `ntf` |
| `UserGroupId` | `ugrp` | `ReportId` | `rpt` |
| `SessionId` | `ses` | `FileId` | `file` |
| `RightGrantId` | `grant` | `SecretId` | `sec` |
| `DraftId` | `draft` | `LicenceId` | `lic` |
| `ChangeSetId` | `chg` | `FederationLinkId` | `fed` |
| `CustomFieldId` | `cf` | `ObservationId` | `obs` |
| `HolidaySetId` | `hol` | `JobId` | `job` |
| `WorkstationId` | `wks` | `IncidentId` | `inc` |

Rules:

- Ids are generated by Watchpoint (never by the database).
- JSON: plain lowercase UUID string. Parsing accepts upper/lower case, rejects other formats
  (braces, no dashes) → `common.value.invalid_format`.
- `ToLogString()` extension returns `"{Prefix}:{Value}"` for logs.
- `Guid.Empty` is never a valid id.
- Version 7 UUIDs sort by their millisecond timestamp; ids created within the same
  millisecond have no defined order (`Guid.CreateVersion7` fills the rest with random bits).

### 4.2 String-based ids

| Type | Pattern | Max length | Example |
|---|---|---|---|
| `TypeId` (device/server type) | `^[a-z][a-z0-9]*(\.[a-z][a-z0-9-]*){1,4}$` | 100 | `ac.door`, `vendor.salto.hotel-room` |
| `CapabilityId` | `^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)?$` | 64 | `doorPosition`, `vendor.saltoDnd` |
| `MemberId` (property/command/event name inside a capability) | `^[a-z][a-zA-Z0-9]*$` | 64 | `position`, `gotoPreset` |
| `PackageId` | `^[a-z][a-z0-9]*(\.[a-z][a-z0-9-]*){1,5}$` | 128 | `watchpoint.integration.salto` |
| `PermissionCode` | `^[a-z][a-zA-Z0-9]*(\.([a-z][a-zA-Z0-9]*\|\*)){1,5}$` | 128 | `alarms.acknowledge`, `commands.openable.open`, `commands.openable.*` (`*` only as a whole segment) |
| `ErrorCode` | `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,4}$` | 128 | `registry.device.not_found` |

Each is a `readonly record struct` with `Value`, `static Result<T> Parse(string)`,
`static T FromTrusted(string)` (no validation; for constants), ordinal equality,
JSON as string.

`PropertyPath` (used across modules): `"<capabilityId>.<memberId>"`, e.g.
`doorPosition.position`; record struct with `Capability` and `Member`.

## 5. Results and errors

### 5.1 `ErrorKind`

```csharp
public enum ErrorKind { Validation, Unauthenticated, Forbidden, NotFound, Conflict,
                        PreconditionFailed, Unprocessable, TooManyRequests, Unavailable, Internal }
```

HTTP mapping is in [README §6.2](../README.md#62-errors-rfc-9457-problem-details) and
implemented by API, not by the Kernel.

### 5.2 `Error`

```csharp
public sealed record Error
{
    public required ErrorCode Code { get; init; }
    public required ErrorKind Kind { get; init; }
    public IReadOnlyDictionary<string, object?> Args { get; init; } = Empty;  // see 5.4
    public IReadOnlyList<FieldError> FieldErrors { get; init; } = [];         // Validation only
    public string MessageKey => "errors." + Code.Value;
    public string? DeveloperDetail { get; init; }   // never sent to clients; logged only

    public static Error Validation(string code, IReadOnlyList<FieldError> fields);
    public static Error NotFound(string code, params (string key, object? value)[] args);
    public static Error Conflict(string code, params (string, object?)[] args);
    public static Error Forbidden(string code, params (string, object?)[] args);
    public static Error Unprocessable(string code, params (string, object?)[] args);
    public static Error Unavailable(string code, params (string, object?)[] args);
    public static Error Internal(string developerDetail);   // code common.internal
    public static Error Create(ErrorKind kind, string code, params (string, object?)[] args); // any kind
    public Error WithArg(string key, object? value);
}

public sealed record FieldError(string Path, ErrorCode Code,
                                IReadOnlyDictionary<string, object?> Args);
// Path = JSON Pointer (RFC 6901) relative to the validated document, e.g. "/settings/port"
```

### 5.3 `Result` and `Result<T>`

```csharp
public readonly struct Result
{
    public bool IsSuccess { get; }
    public Error Error { get; }                 // throws InvalidOperationException if success
    public static Result Success();
    public static Result Failure(Error error);
    public static implicit operator Result(Error error);
}

public readonly struct Result<T>
{
    public bool IsSuccess { get; }
    public T Value { get; }                     // throws InvalidOperationException if failure
    public Error Error { get; }                 // throws InvalidOperationException if success
    public static implicit operator Result<T>(T value);
    public static implicit operator Result<T>(Error error);
    public bool TryGetValue([MaybeNullWhen(false)] out T value, [MaybeNullWhen(true)] out Error error);
    public Result ToResult();
}
```

`Result.Success<T>(value)` and `Result.Failure<T>(error)` are the named alternatives of the
implicit conversions. Error codes passed to the `Error` factories are validated against the
`ErrorCode` pattern (`ArgumentException` otherwise).

Extensions (`ResultExtensions`; Task/ValueTask versions in `ResultTaskExtensions`, where the
variants taking an asynchronous function are named `BindAsync`): `Map`, `Bind`, `Ensure(predicate, error)`, `Match`,
`Tap`, `MapError`, async versions on `Task<Result<T>>` / `ValueTask<Result<T>>`, and
`Combine(params Result[])` which merges validation errors (field errors concatenated;
otherwise the first error wins). Precisely: any non-validation failure → the first one wins;
a single validation failure is returned unchanged; several are merged into one
`common.validation.failed` whose field errors are concatenated in order (a validation error
without field errors contributes one field error with an empty path, its code and its args).

Rules:

- `default(Result<T>)` is invalid; accessing it throws (`IsSuccess` false and `Error` throws
  "uninitialised result") — the analyzer rule `WP0001` (in TST) flags `default` results.
- Business failures are never thrown as exceptions across module boundaries.

### 5.4 Error and message arguments

Allowed argument value types (checked by `Error`/`FieldError`/`Message` constructors in all builds — the check is
cheap and K-U-025 runs in the Release CI build — and
by unit tests of each module): `string`, `int`, `long`, `double`, `decimal`, `bool`,
`DateTimeOffset`, `Guid`, any `IEntityId`, string-based ids, `IReadOnlyList<string>`.
Anything else → `ArgumentException` (programming error). Names of arguments are camelCase.

A time is always passed as `DateTimeOffset`, never as a text that the module makes (WP0007): only the client knows the
language and the time zone of the reader. Where arguments travel as text (answers of the API, messages between nodes,
stored records) the time is ISO 8601 in UTC with milliseconds, `yyyy-MM-ddTHH:mm:ss.fffZ`; `ArgumentText.Of` writes it, and
every place that turns arguments into text uses it. The UI shows such an argument as a time (UIC §8.2).

### 5.5 Common errors (`CommonErrors`)

| Code | Kind | Args | Used when |
|---|---|---|---|
| `common.validation.failed` | Validation | — | Container for field errors |
| `common.value.required` | (field) | — | Missing value |
| `common.value.invalid_format` | (field) | `expected` | Bad format (id, date, pattern) |
| `common.value.out_of_range` | (field) | `min`, `max` | Number outside range |
| `common.value.too_long` | (field) | `max` | String/list too long |
| `common.value.too_short` | (field) | `min` | |
| `common.value.not_allowed` | (field) | `allowed` | Value not in allowed list |
| `common.value.duplicate` | (field) | `value` | Duplicate in a list |
| `common.not_found` | NotFound | `entity`, `id` | Generic not found |
| `common.version.conflict` | PreconditionFailed | `expected`, `actual` | ETag mismatch |
| `common.cursor.invalid` | Validation | — | Bad paging cursor |
| `common.sort.invalid_field` | Validation | `field`, `allowed` | |
| `common.time.invalid_local` | Validation | `local`, `reason` (`gap`/`overlap`) | Local time skipped or repeated by a DST change, rejected by `AmbiguityPolicy.Reject` |
| `common.unauthenticated` | Unauthenticated | — | |
| `common.forbidden` | Forbidden | `permission` | |
| `common.rate_limited` | TooManyRequests | `retryAfterSeconds` | |
| `common.unavailable` | Unavailable | `dependency` | DB/NATS down |
| `common.internal` | Internal | — | Unexpected failure |

Codes are constants of `CommonErrorCodes` (e.g. `CommonErrorCodes.ValueRequired`). Factories are
methods of `CommonErrors`: those ending in `At` return a `FieldError` for a JSON Pointer path
(`RequiredAt`, `InvalidFormatAt`, `OutOfRangeAt`, `TooLongAt`, `TooShortAt`, `NotAllowedAt`,
`DuplicateAt`); the others return an `Error` (`ValidationFailed`, `InvalidFormat` and `OutOfRange`
for a single value with kind Validation, `NotFound`, `VersionConflict`, `CursorInvalid`,
`SortInvalidField`, `Unauthenticated`, `Forbidden`, `RateLimited`, `Unavailable`, `Internal`).

## 6. Time

- All modules depend on **`TimeProvider`** (registered as `TimeProvider.System`; tests use
  `FakeTimeProvider`). "IClock" in the README means this.
- `TimeProviderExtensions.UtcNowMs(this TimeProvider)` returns `DateTimeOffset` truncated to
  milliseconds with offset zero (storage precision everywhere is milliseconds).
- `SiteTimeZone` (NodaTime):

```csharp
public sealed class SiteTimeZone
{
    public static Result<SiteTimeZone> FromIana(string tzId);   // "Europe/Paris"; invalid → common.value.invalid_format
    public string Id { get; }
    public LocalDateTime ToLocal(DateTimeOffset utc);
    public Result<DateTimeOffset> ToUtc(LocalDateTime local, AmbiguityPolicy policy); // gaps/overlaps per policy
}
public enum AmbiguityPolicy { EarlierOffset, LaterOffset, Reject }
```

  `EarlierOffset`/`LaterOffset` pick the earlier/later **instant**: in an overlap, the first or
  second occurrence; in a gap, the local time read with the offset after the gap (earlier
  instant) or shifted forward by the gap length (later instant; Paris 2026-03-29 02:30 → 01:30Z).
  `Reject` fails with `common.time.invalid_local` for both.

- JSON: `DateTimeOffset` written as `yyyy-MM-ddTHH:mm:ss.fffZ` (always UTC, `Z`); reading
  accepts any ISO 8601 with offset and converts to UTC; values without offset are rejected
  (`common.value.invalid_format`).
- `TimeSpan` in configuration documents and API: ISO 8601 duration (`PT10S`, `PT1H30M`,
  `P1D`, `P1W`, fractional seconds, leading `-` for negative); months and years are rejected
  (ambiguous). Written with days, hours, minutes, seconds (`P1DT2H`, zero = `PT0S`). Converter:
  `Iso8601DurationConverter`. Date reading also truncates to milliseconds.

### 6.1 Singleton work gate (`ILeaseGate`)

Work that must run on one node of a cluster at a time (registry outbox publisher, PIP §5.5; later HIS
consumers, NOT delivery, SCH timers) waits on a gate instead of referencing the cluster module:

```csharp
public interface ILeaseGate
{
    // Completes when this node holds the lease; the returned token is cancelled when it is lost.
    ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct);
}
public sealed class AlwaysHeldLeaseGate : ILeaseGate { }   // single node / M1: completes at once, never cancelled
```

CLU (T9.01) registers its lease-backed implementation (CLU §5); hosts without CLU register
`AlwaysHeldLeaseGate`. Added in T1.09c (2026-11 review, D7).

### 6.2 Work ownership (`IWorkOwnership`, namespace `Watchpoint.Kernel.Cluster`, T9.01)

PIP, IRT and CMD run only the partitions and connections this node owns, and fence their side effects with the
owning lease's token, without referencing the cluster module (CLU §5–§6):

```csharp
public readonly record struct OwnedWork(int Partition, ConnectionId Connection)   // OfPartition(p) / OfConnection(id)
{ public bool IsPartition => Partition >= 0; }
public sealed record WorkOwnershipChange(OwnedWork Work, bool Gained, ulong? Fence);

public interface IWorkOwnership
{
    bool IsClustered { get; }                          // false: owns everything, no fences
    bool OwnsPartition(int partition);
    ulong? PartitionFence(int partition);              // lease token while owned
    ulong? PartitionLease(int partition);              // token of the current lease, whichever node holds it (PIP §8.1)
    bool OwnsConnection(ConnectionId connection);
    ulong? ConnectionFence(ConnectionId connection);
    void DeclareConnections(IReadOnlyCollection<ConnectionId> connections);   // the connections IRT runs when owned
    void ReportFencedOut(int partition);               // a fenced write found another writer: give the lease up
    event Action<WorkOwnershipChange>? Changed;
}
public sealed class SingleNodeWorkOwnership : IWorkOwnership { }   // M1 / no cluster: owns all, null fences, no events
```

PIP registers `SingleNodeWorkOwnership` with `TryAdd`; CLU replaces it with its `OwnershipService`.
`Watchpoint.Kernel.Testing.TestWorkOwnership` is a clustered fake (`Gain`, `Lose`, `HeldElsewhere`).

### 6.3 What outlasts a stop (namespace `Watchpoint.Kernel.Shutdown`, #924)

```csharp
public sealed class OutlastingToken : IDisposable   // cancelled so long after another one: for what was begun outside and must be noted
{
    public OutlastingToken(TimeSpan by, TimeProvider time, CancellationToken stop);
    public CancellationToken Token { get; }
}
public interface IOutsideWork                       // work of a module outside, ended first when the node stops (HST §5.3)
{
    string Name { get; }                            // in the log
    void BeginNothing();                            // at once and for all modules, before any of them ends
    Task FinishAsync(CancellationToken ct);         // within its own limit; with nothing under way at once
}
```

Before the work begins its caller asks the stop itself (`ThrowIfCancellationRequested`): the token is for what has begun.

`DataFolderLock` (#985, #1001) gives one data folder to one process until it ends, however it ends: a node, `wpctl` (HST §4) and a remote integration host (IHO §8). It is here because the
Kernel is the only project all three use.

## 7. Paging, sorting, cursors

```csharp
public sealed record PageRequest(int Limit = 100, string? Cursor = null)
{
    public const int MaxLimit = 1000;
    public static Result<PageRequest> Create(int? limit, string? cursor); // limit 1..1000
}
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record SortSpec(IReadOnlyList<SortField> Fields)
{
    // "name,-createdAt" → [name asc, createdAt desc]; validated against allowed fields
    public static Result<SortSpec> Parse(string? text, IReadOnlySet<string> allowed, SortSpec @default);
}
public sealed record SortField(string Name, bool Descending);

public static class CursorCodec
{
    // Cursor = base64url(UTF-8 JSON {"v":1,"k":[...last sort key values...],"id":"<uuid>"})
    public static string Encode(int version, IReadOnlyList<object?> keyValues, Guid lastId);
    public static Result<DecodedCursor> Decode(string cursor, int expectedVersion);
    public static Result<DecodedCursor> Decode(string cursor, int expectedVersion, ILogger? logger); // logs 1001
}
public sealed record DecodedCursor(IReadOnlyList<JsonElement> KeyValues, Guid LastId);
```

Key values: `null`, `string`, `bool`, `int`, `long`, `double`, `decimal`, `DateTimeOffset` (UTC
ms string), `Guid`, ids, enums (as numbers); anything else → `ArgumentException`. Unknown or
missing members in a decoded cursor → `common.cursor.invalid`.

Keyset paging only (no offsets). The `id` tie-breaker makes paging stable. Cursors are
opaque to clients; a cursor from another query or version → `common.cursor.invalid`.

## 8. Texts

### 8.1 `Message` (translatable system text)

```csharp
public sealed record Message(string Key, IReadOnlyDictionary<string, object?> Args)
{
    public static Message Of(string key, params (string name, object? value)[] args);
}
```

Used for events, notices and anything shown to users that is produced by the system. Keys
are dotted, at least two segments, each starting with a lowercase letter
(`^[a-z][a-zA-Z0-9_]*(\.[a-z][a-zA-Z0-9_]*)+$`, e.g. `events.door.forced.title`); an invalid key
→ `ArgumentException`. Argument rules as §5.4 (checked in all builds).

### 8.2 `LocalizedName` (user content)

```csharp
public sealed record LocalizedName(string Default, IReadOnlyDictionary<string, string> Translations)
{
    public static LocalizedName Of(string @default);           // no translations
    public string Resolve(string culture);  // exact culture → neutral ("fr-CA" → "fr") → Default
    public IReadOnlyList<FieldError> Validate(string path);   // NameRules + culture keys
}
```

JSON: `{ "default": "Main entrance", "translations": { "fr": "Entrée principale", "ar": "المدخل الرئيسي" } }`.
Translations keys must be in `SupportedCultures.All` (`common.value.not_allowed` at
`<path>/translations/<key>` otherwise); `default` and translations follow `NameRules`. A missing
`translations` member reads as empty.

### 8.3 `SupportedCultures`

`All = ["en", "fr", "ar"]` (v1); `RightToLeft = ["ar"]`; `Default = "en"`; helpers
`IsSupported(culture)`, `IsRightToLeft(culture)` (neutral culture used). Adding a culture is a
code change in one place.

### 8.4 `NameRules`

Display names (devices, servers, locations, users' display names, rules…):

- length 1–200 (UTF-16 code units after NFC); no control characters (Unicode category Cc); no
  leading/trailing whitespace (rejected, not trimmed); stored NFC-normalised
  (`NameRules.Normalize`). Errors: blank → `common.value.required`, too long →
  `common.value.too_long`, control characters or outer whitespace → `common.value.invalid_format`.
- Comparison for uniqueness (where a module requires it): `string.Compare(a, b,
  CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace)`
  after NFC.
- `NameRules.Validate(string? value, string path)` → `IReadOnlyList<FieldError>`;
  `NameRules.Compare(a, b)` / `AreEquivalent(a, b)` implement the uniqueness comparison.

## 9. JSON and validation helpers

### 9.1 `WatchpointJson`

```csharp
public static class WatchpointJson
{
    // camelCase, enums as camelCase strings, UTC date converter, ISO duration converter,
    // id converters, MaxDepth 64, NumberHandling Strict, no NaN/Infinity,
    // UnmappedMemberHandling per profile.
    public static JsonSerializerOptions Create(JsonProfile profile, params IJsonTypeInfoResolver[] resolvers);
}
public enum JsonProfile
{
    Api,            // unknown members ignored on input (forward compatibility of clients)
    Document,       // configuration documents: unknown members rejected
    Log             // event log records: unknown members ignored (newer writers), never throws on extra fields
}
```

Every module declares its own `JsonSerializerContext` (source generation) and passes it to
`Create`. Reflection-based serialisation is disabled in the host
(`JsonSerializerIsReflectionEnabledByDefault=false`).

A context that is used with its own options (`…Json.Default`), not through `Create`, names `CamelCaseEnumConverter<TEnum>` for each of its enums:
`UseStringEnumConverter` alone writes the names of the code (`Monday`), whatever the naming policy of the properties. A test looks at every context (CFG-U-184).

### 9.2 `ValidationBuilder`

```csharp
var v = new ValidationBuilder();
v.Required("/name", dto.Name)
 .Name("/name", dto.Name)                 // NameRules
 .Range("/settings/port", dto.Port, 1, 65535)
 .MaxLength("/description", dto.Description, 2000)
 .Pattern("/code", dto.Code, Regex, expected: "lowercase letters")
 .Custom("/items", () => CheckItems(dto.Items));   // returns IEnumerable<FieldError>
Result result = v.Build();   // Success, or Error common.validation.failed with all field errors
```

Collects **all** problems (does not stop at the first). Paths are JSON Pointers; `JsonPointer`
(`Escape`, `Combine`, `Append`) escapes `~` and `/` in segment names. Rules other than `Required`
skip `null` values. `Custom` errors carry paths relative to the given path, which is prefixed.
`Add`/`AddRange` add ready-made field errors. `new ValidationBuilder(ILogger)` logs event 1002
on failure.

### 9.3 `Guard`

`Guard.NotNull`, `NotEmpty`, `InRange` — throw `ArgumentException` family; only for
programming errors (parameters from code, not from users).

### 9.4 `ServerCertificate` (namespace `Watchpoint.Kernel.Security`, #953)

The one check of a server's certificate where the trust of the system is not used; the connectors' HTTP (INT §10), the
notification channels (NOT) and the directory (IDN §8) share it.

- `IsIssuedUnder(certificate, sent, errors, roots)`: the certificate carries the name of the address, is valid now, is meant for
  a server (a certificate that names no usage is) and was issued under one of `roots`, also through intermediates that the
  server sent. Revocation is not asked: an own CA mostly has no list that can be reached.
- `PublicKeySha256(certificate)`: SHA-256 of the SubjectPublicKeyInfo, the pin `openssl` and `curl` show.
- `ParsePin(text)`: a pin as a person writes it, 32 bytes in hex (also with colons) or base64, also after `sha256/`; else `null`.

## 10. Values (`WpValue`)

The single representation of a property value, command argument or event payload field,
used by MOD, PIP, STA, CMD, ALM, EXP and by connectors (through the integration contract).

```csharp
public enum WpValueKind { Null, Bool, Int, Decimal, Enum, String, Timestamp, Duration, Geo, List, Object }

public readonly struct WpValue : IEquatable<WpValue>
{
    public WpValueKind Kind { get; }
    public static readonly WpValue Null;
    public static WpValue Bool(bool v);
    public static WpValue Int(long v);
    public static WpValue Decimal(decimal v);
    public static WpValue Enum(string code);                // code pattern ^[a-z][a-zA-Z0-9]*$
    public static WpValue String(string v);
    public static WpValue Timestamp(DateTimeOffset utc);    // converted to UTC, ms precision
    public static WpValue Duration(TimeSpan v);
    public static WpValue Geo(double lat, double lon, double? alt = null);
    public static WpValue List(IReadOnlyList<WpValue> items);
    public static WpValue Object(JsonElement value);        // cloned, immutable

    public bool AsBool(); public long AsInt(); public decimal AsDecimal(); public string AsEnum();
    public string AsString(); public DateTimeOffset AsTimestamp(); public TimeSpan AsDuration();
    public GeoPoint AsGeo(); public IReadOnlyList<WpValue> AsList(); public JsonElement AsObject();
    // As*() throw InvalidOperationException on kind mismatch; TryAs*() variants return bool.
}
public readonly record struct GeoPoint(double Latitude, double Longitude, double? Altitude);

// Shared by MOD, PIP, STA and the integration contract (which may only depend on the Kernel):
public enum Quality { Good, Uncertain, Bad, Stale }
public enum Connectivity { Online, Degraded, Offline, Unknown }
```

- Equality: same kind and equal value (`Decimal` compared numerically: `1.0 == 1.00`;
  `Object` compared by canonical JSON; `List` element-wise).
- JSON form (`WpValueJsonConverter`), used in the event log, API and documents:
  `{"k":"bool","v":true}`, `{"k":"int","v":5}`, `{"k":"dec","v":"21.5"}` (decimal as string to
  keep precision), `{"k":"enum","v":"open"}`, `{"k":"str","v":"text"}`,
  `{"k":"ts","v":"2026-11-03T09:00:00.000Z"}`, `{"k":"dur","v":"PT10S"}`,
  `{"k":"geo","v":[48.85,2.35]}`, `{"k":"list","v":[…]}`, `{"k":"obj","v":{…}}`, `{"k":"null"}`.
  A **compact form** without kind (plain JSON value) is accepted where the target type is known
  (API inputs validated against a property definition); MOD converts it.
  The compact form is read with
  `public static Result<WpValue> ReadCompact(JsonElement json, WpValueKind? targetKind)`: JSON
  `null` → `Null`; decimals accept a number or a string; lists have no compact form; no target
  kind → `common.value.invalid_format`.
- `Object` requires a JSON object; `Geo` requires latitude −90…90, longitude −180…180, finite
  values (`ArgumentOutOfRangeException`).
- Size limits, enforced when **reading JSON** (full and compact forms): strings 16 KB (UTF-8),
  lists 1,000 items, objects 16 KB serialised (canonical JSON), depth 8 (a scalar is depth 1; each
  list level and each JSON object/array level of an `obj` adds one) → `JsonException` /
  `common.value.too_long`.

## 11. Observability

`KernelLog` (source-generated `LoggerMessage`):

| EventId | Level | Message |
|---|---|---|
| 1001 | Warning | Invalid cursor received: {Reason} |
| 1002 | Debug | Validation failed with {Count} field errors at {Paths} |

No metrics, no health checks.

## 12. Security

- `CursorCodec.Decode` limits input length (2 KB) and JSON depth (8) to avoid abuse.
- `DeveloperDetail` of errors is never serialised by API (enforced by API tests).

## 13. Tests

All tests are unit tests in `tests/service/Watchpoint.Kernel.Tests`.

### 13.1 Identifiers (T0.03)

| Id | Test | Given / When / Then |
|---|---|---|
| K-U-001 | `New` creates version 7 UUIDs | When `DeviceId.New()` twice → values differ; `Value.Version == 7` |
| K-U-002 | Ids sort by creation time | Given ids created at t1 < t2 (FakeTimeProvider not needed; create sequentially) → `id1.CompareTo(id2) < 0` |
| K-U-003 | `From(Guid.Empty)` throws | → `ArgumentException` |
| K-U-004 | `ToString` is lowercase D format | `DeviceId.From(Guid.Parse("0192F3A4-…"))` → `"0192f3a4-…"` |
| K-U-005 | `TryParse` accepts upper and lower case | `"0192F3A4-…"` and lower-case → true, equal values |
| K-U-006 | `TryParse` rejects braces, no-dash, empty, null, garbage | each → false |
| K-U-007 | JSON round-trip | Serialise record `{ id: DeviceId }` → `{"id":"0192…"}`; deserialise → equal |
| K-U-008 | JSON rejects invalid id | `{"id":"x"}` → `JsonException` with path `$.id` |
| K-U-009 | Different id types are not interchangeable | Compile-time check: a method taking `DeviceId` does not accept `ServerId` (verified by a Roslyn compilation test snippet) |
| K-U-010 | `ToLogString` | `DeviceId` → `"dev:0192…"` |
| K-U-011 | `TypeId.Parse` valid values | `ac.door`, `vendor.salto.hotel-room` → success |
| K-U-012 | `TypeId.Parse` invalid values | `Ac.Door`, `door`, `ac..door`, `ac.door.`, 101 chars → `common.value.invalid_format` |
| K-U-013 | `CapabilityId`, `MemberId` patterns | valid/invalid tables |
| K-U-014 | `PackageId`, `PermissionCode`, `ErrorCode` patterns | valid/invalid tables, including `commands.openable.*` allowed for permissions |
| K-U-015 | `PropertyPath.Parse` | `doorPosition.position` → (doorPosition, position); `position` → invalid |

### 13.2 Results and errors (T0.03)

| Id | Test | Given / When / Then |
|---|---|---|
| K-U-016 | Success result exposes value | `Result<int> r = 5` → `IsSuccess`, `Value == 5`; `Error` throws `InvalidOperationException` |
| K-U-017 | Failure result exposes error | `Result<int> r = CommonErrors.NotFound(...)` → `!IsSuccess`; `Value` throws |
| K-U-018 | `default(Result<T>)` access throws | `default(Result<int>).Error` → `InvalidOperationException("uninitialised result")` |
| K-U-019 | `Map` on success and failure | success maps; failure passes the same error instance |
| K-U-020 | `Bind` short-circuits | second function not called after failure |
| K-U-021 | `Ensure` | predicate false → given error |
| K-U-022 | `Combine` merges validation errors | two validation failures with 1 and 2 field errors → one validation error with 3 field errors in order |
| K-U-023 | `Combine` with a non-validation error | first non-validation error wins |
| K-U-024 | `MessageKey` derived from code | `registry.device.not_found` → `errors.registry.device.not_found` |
| K-U-025 | Disallowed argument types rejected | `Error.NotFound("x.y", ("a", new object()))` → `ArgumentException` |
| K-U-026 | Async extensions | `Task<Result<int>>.Map(...)` works and propagates failures |
| K-U-027 | `WithArg` returns a new error | original unchanged |

### 13.3 Time and paging (T0.03)

| Id | Test | Given / When / Then |
|---|---|---|
| K-U-028 | `UtcNowMs` truncates to milliseconds | FakeTimeProvider at `…:30.1234567Z` → `…:30.123Z`, offset 0 |
| K-U-029 | `PageRequest.Create` limits | null → 100; 0 → invalid; 1001 → `common.value.out_of_range` with min 1, max 1000 |
| K-U-030 | `SortSpec.Parse` | `"name,-createdAt"` → two fields; unknown field → `common.sort.invalid_field` with allowed list; null → default |

### 13.4 Cursors, time zones, JSON, texts, validation (T0.04)

| Id | Test | Given / When / Then |
|---|---|---|
| K-U-031 | Cursor round-trip | Encode(v1, ["Lobby", 3], id) → Decode(…,1) returns same values |
| K-U-032 | Cursor version mismatch | Decode with expectedVersion 2 → `common.cursor.invalid` |
| K-U-033 | Cursor garbage / too long / too deep | random base64, 3 KB string, nested JSON depth 9 → `common.cursor.invalid` |
| K-U-034 | `SiteTimeZone.FromIana` | `Europe/Paris` ok; `Mars/Base` → invalid format |
| K-U-035 | DST gap handling | Paris 2026-03-29 02:30 local with `Reject` → failure; with `LaterOffset` → 01:30Z |
| K-U-036 | DST overlap handling | Paris 2026-10-25 02:30 local: `EarlierOffset` → 00:30Z, `LaterOffset` → 01:30Z |
| K-U-037 | Date JSON writing | `DateTimeOffset(2026,11,3,10,0,0, +01:00)` → `"2026-11-03T09:00:00.000Z"` |
| K-U-038 | Date JSON reading | `"2026-11-03T10:00:00+01:00"` → 09:00Z; `"2026-11-03T10:00:00"` (no offset) → `JsonException` |
| K-U-039 | Duration JSON | `PT10S` ↔ 10 s; `P1D` ↔ 1 day; `P1M` → rejected; `"00:00:10"` → rejected |
| K-U-040 | `JsonProfile.Document` rejects unknown members | extra property → `JsonException` with path |
| K-U-041 | `JsonProfile.Api` ignores unknown members | extra property → ignored |
| K-U-042 | `JsonProfile.Log` ignores unknown members | extra property → ignored |
| K-U-043 | Enums as camelCase strings | `ErrorKind.PreconditionFailed` → `"preconditionFailed"`; numeric input rejected |
| K-U-044 | `NaN` rejected | double NaN serialisation → exception |
| K-U-045 | `Message.Of` arguments | stores args; disallowed type → `ArgumentException` |
| K-U-046 | `LocalizedName.Resolve` fallback | translations {fr} → `fr-CA` resolves fr; `de` resolves default |
| K-U-047 | `LocalizedName` validation | translation key `de` → field error `/translations/de` `common.value.not_allowed` |
| K-U-048 | `NameRules` valid names | "Main entrance", Arabic "المدخل", 200 chars → ok |
| K-U-049 | `NameRules` invalid names | "", "  ", 201 chars, "a\u0007b", " lead" → respective field errors |
| K-U-050 | `NameRules` NFC normalisation and comparison | "é" (decomposed) equals "É" (composed) for uniqueness comparison |
| K-U-051 | `ValidationBuilder` collects all errors | three failing rules → one error with three field errors, correct paths and codes |
| K-U-052 | `ValidationBuilder` success | no failing rule → `Result.Success()` |
| K-U-053 | JSON Pointer escaping | segment `a/b~c` → `/a~1b~0c` |
| K-U-054 | `Guard` throws argument exceptions | null → `ArgumentNullException` with parameter name |
| K-U-055 | Public API snapshot | the public API of `Watchpoint.Kernel` matches `PublicAPI.Shipped.txt` (Microsoft.CodeAnalysis.PublicApiAnalyzers) — additive changes only |
| K-U-056 | `WpValue` factories and accessors | each kind created and read back; wrong accessor → `InvalidOperationException`; `TryAs` false |
| K-U-057 | `WpValue` equality | `Decimal(1.0) == Decimal(1.00)`; `Int(1) != Decimal(1)`; lists and objects by content |
| K-U-058 | `WpValue` JSON round-trip for every kind | serialise → deserialise → equal; decimal written as string |
| K-U-059 | `WpValue` timestamp normalisation | +02:00 input → UTC, ms precision |
| K-U-060 | `WpValue` enum code validation | `Enum("Open")` → `ArgumentException` |
| K-U-061 | `WpValue` size and depth limits | 17 KB string, 1,001 items, depth 9 → rejected when reading JSON |
| K-U-062 | Compact JSON form accepted only with a target hint | `ReadCompact(json, WpValueKind.Decimal)` of `21.5` → `Decimal(21.5)`; without hint → error |
| K-U-063 | `AlwaysHeldLeaseGate` completes at once with a token that is never cancelled | `WaitUntilHeldAsync("x", ct)` completes synchronously; returned token `CanBeCanceled == false` |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T0.03 | §4, §5, §6, §7 (except cursors) | K-U-001…K-U-030 |
| T0.04 | §7 cursors, §8, §9, §10, §11, `Watchpoint.Kernel.Testing` | K-U-031…K-U-062 |
| T1.09c | §6.1 (`ILeaseGate`, `AlwaysHeldLeaseGate`) | K-U-063 |
