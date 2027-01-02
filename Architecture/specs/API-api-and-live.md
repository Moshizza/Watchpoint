# API — REST Framework and Live Hub

| | |
|---|---|
| Spec id | API |
| Projects | `src/service/Watchpoint.Api` (framework, hub, system endpoints); modules own their endpoints |
| Milestone | M1 |
| Tasks | T1.19 (§4–§7), T1.20 (§8–§10) |
| Design docs | [API and live protocol](../../docs/modules/api-and-protocol.md), [Architecture README §6](../README.md#6-conventions--api) |

## 1. Purpose and scope

- The **HTTP pipeline** every endpoint runs through: authentication, authorisation, client-kind
  checks, rate limiting, errors as problem details, paging, ETags, idempotency, OpenAPI.
- The **live hub**: one SignalR connection per client with typed subscriptions, snapshots and
  deltas, sequence numbers, resume, coalescing and limits.
- System endpoints (`/system/*`).

Endpoints of each domain are specified in the module's spec (REG §11, STA §7, IRT §10, MOD §7,
IDN §7.2, …) and implemented in the module with the helpers defined here.

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, IDN (token validation, sessions), RGT (permissions, from M3; M1 fallback §5.2), STO (idempotency table), ASP.NET Core minimal APIs, `Microsoft.AspNetCore.OpenApi`, SignalR + `Microsoft.AspNetCore.SignalR.Protocols.MessagePack`, rate limiting middleware | All modules exposing endpoints or live topics; all clients |

## 3. Project layout

```
Watchpoint.Api/
├── Contracts/
│   ├── EndpointConventions.cs        RequirePermission, RequireClientKind, ConfigurationEndpoint, Versioned…
│   ├── HttpResults.cs                Result → IResult mapping
│   ├── PagingBinding.cs, SortBinding.cs
│   ├── ICurrentUser.cs               per-request identity (user, session, client kind, language, permissions access)
│   ├── Live/ILiveTopic.cs, ILiveSubscription.cs, LiveMessages.cs, SubscriptionRequest.cs
│   └── ApiErrors.cs
├── Internal/
│   ├── Pipeline/ProblemDetailsWriter.cs, ExceptionHandler.cs, RequestLogging.cs, RateLimits.cs
│   ├── Auth/JwtAuthenticationHandler.cs, PermissionFilter.cs, ClientKindFilter.cs, SessionTouchMiddleware.cs
│   ├── Idempotency/IdempotencyFilter.cs, IdempotencyStore.cs
│   ├── OpenApi/OpenApiSetup.cs
│   ├── Live/LiveHub.cs, ConnectionState.cs, OutboundQueue.cs, SubscriptionRouter.cs, TokenRenewal.cs
│   ├── Live/Topics/DevicesTopic.cs, AggregatesTopic.cs, ConnectionsTopic.cs, SystemTopic.cs, JobsTopic.cs
│   └── System/SystemEndpoints.cs
├── ApiModule.cs
└── ApiLog.cs                          event ids 2000–2199
```

As built (T1.19): the host module is `Watchpoint.Host/Modules/ApiModule.cs`; `Internal/System` is
`Internal/Platform` (a `System` namespace segment shadows `System.*`). The API references IDN (token validation), so
the IDN endpoints (§7) are in `Internal/Accounts/AuthEndpoints.cs`. Every other module references the API and maps
its own endpoints with these helpers (`RegistryEndpoints`, `StateEndpoints`, `ModelEndpoints`, `PackageEndpoints`,
`ConnectionEndpoints` in each module's `Contracts/`); the API never references a domain module, so the live topics
over REG/STA (§8.5, T1.20) belong to the module that owns the data (e.g. `DevicesTopic` in STA) or to a project above both.
Idempotency records use the configuration store (`ApiStorage.AddApiStorage`, schema `wp_api`); without storage
(unit tests) they are held in node memory.

## 4. HTTP pipeline (in order)

| # | Middleware | Behaviour |
|---|---|---|
| 1 | Forwarded headers | Only when `Http:TrustedProxies` is set (CIDR list); otherwise ignored |
| 2 | HSTS, HTTPS redirection | HSTS only when `Web:Hsts` is on (WEB §7); redirection in Production only, on the main endpoint |
| 3 | Exception handler | Unhandled exception → 500 problem details `common.internal` with `traceId`; exception logged (2001 Error). Two transactions that met in the database (STO §7.5) → 409 `storage.write.busy` (2038) |
| 4 | Request logging | One structured line per request at Information for mutating methods, Debug for GET: method, route template (not raw path), status, duration, user id, session id, client kind; **never** query strings containing `access_token`, bodies or headers |
| 5 | Response compression | Brotli/gzip for JSON and SVG responses ≥ 1 KB; never for already compressed content (images, archives) |
| 6 | Rate limiting | §4.2 — runs **after** rows 7–8 (as built, T1.19): the authenticated partition key is the session |
| 7 | Authentication | JWT bearer (`Authorization: Bearer`), or `access_token` query parameter **only** for `/hub/v1` negotiate/connect; validation by IDN (§6.2 of IDN), session revocation check; a web session also from where it comes (WEB §7, 403) |
| 8 | Session touch | `ISessionRegistry.Touch` for authenticated requests |
| 9 | Endpoint filters | Permission, client kind, idempotency, ETag (per endpoint conventions); the client kind of a configuration endpoint before the body is read (§5.3); before them a body-limit check (§4.1: a declared `Content-Length` over the endpoint's limit → 413 `api.request.too_large`), then the write gate: while an `IApiWriteGate` registered by a module answers an error (CLU: `cluster.no_quorum` on an isolated node, T9.01), mutating requests under `/api/` except `/api/v1/auth/` and `.OperationRead()` answer that error and every response carries `Wp-Read-Only: <code>` (the clients' banner). A gate with `OperationReadsOnly` (`identity.sessions.unconfirmed`, IDN §6.2; `rights.unconfirmed`, RGT §11.1) leaves signed-in users only `.OperationRead()` endpoints, anonymous reads and sign-out, and refuses refresh and what is open to all but answers to a right of its own (`.CarriesOwnRight()`: file contents, FIL §6.1) |
| 10 | CORS | No CORS policy (same origin only); the web client is served by the node |

### 4.1 Limits

Request body default 10 MB (endpoint-specific overrides: package upload 500 MB, plan upload
50 MB), JSON max depth 32, header size 32 KB, URL length 8 KB, request timeout 60 s for normal
endpoints (long operations return `202` + job id, §6.6).

Without sign-in — an endpoint marked `AllowAnonymous`, or any request that carries no valid token (bodies are read before
permissions are checked) — the body limit is 64 KiB (`ApiConventions.MaxUnauthenticatedBodyBytes`), whatever the endpoint
allows a signed-in user. Only connectors' callbacks, which authenticate themselves, declare more (1 MiB, IRT §8). A
refusal answers 413 `api.request.too_large`, is logged at most once a minute (2003) and counts in the request metrics.

### 4.2 Rate limits

| Policy | Partition key | Limit |
|---|---|---|
| `anonymous` | remote IP | 10 requests/s, burst 20 |
| `authenticated` | session id | 50 requests/s, burst 100 |
| `signin` | IP and login (IDN) | IDN §7.1 |
| `heavy` (history queries, exports, discovery) | session id | 2 concurrent, queue 4 |

Exceeded → 429 problem `common.rate_limited` with `Retry-After`.

## 5. Endpoint conventions

### 5.1 Registration

```csharp
// In a module's MapEndpoints:
var g = endpoints.MapGroup("/api/v1/devices").WithTags("Devices");
g.MapGet("/", ListDevices).RequirePermission(Permissions.DevicesView).WithPaging().Produces<PageDto<DeviceDto>>();
g.MapPatch("/{id}", PatchDevice).RequirePermission(Permissions.RegistryEdit).ConfigurationEndpoint().Versioned();
```

| Convention | Meaning |
|---|---|
| `.RequirePermission(code)` | Permission filter (§5.2); `.AllowAnonymous()` must be explicit for anonymous endpoints |
| `.RequireAuthentication()` | Authenticated user, no specific permission (e.g. `/auth/me`, own jobs and sessions, MOD reads) → 401 when anonymous |
| `.ConfigurationEndpoint()` | Requires client kind `desktop` (§5.3) and marks the operation `x-wp-config` in OpenAPI |
| `.RequireClientKind(params ClientKind[])` | Explicit client kind restriction |
| `.Versioned()` | Requires `If-Match` on PATCH/PUT/DELETE (428 `common.version.required` if missing) and writes `ETag` on responses |
| `.Idempotent()` | Honours `Idempotency-Key` (§5.5) |
| `.Repeatable()` | Hands `Idempotency-Key` on to what runs the request (§5.5) |
| `.WithPaging(defaultLimit = 100)` | Binds `limit`, `cursor`, `sort` |
| `.Heavy()` | Applies the `heavy` rate limit policy |
| `.OperationRead()` | A read of the operation side: goes on when the node cannot confirm the sessions (IDN §6.2). Everything not marked is refused then, so a new endpoint is refused by default; never for configuration, administration or exports. With `?view=configuration` (REG §11) a marked endpoint is refused too. The list is fixed by IDN-U-169. Live topics have `ILiveTopic.OperationRead` |

An architecture test (API-U-030) asserts every endpoint has exactly one of
`RequirePermission`/`RequireAuthentication`/`AllowAnonymous`, and a unique operation id (`WithName`); the host runs
the same check (`ApiConventions.Validate`) before it listens, and a host-wide test composes every module.

### 5.2 Permission filter

```csharp
public interface ICurrentUser
{
    UserId UserId { get; }
    SessionId SessionId { get; }
    ClientKind ClientKind { get; }
    string? WorkstationId { get; }          // of the session (claim wks), null when it has none
    string? WorkstationName { get; }        // what the client calls it, not verified (claim wkn): to show only
    bool IsAdministrator { get; }
    string Language { get; }
    ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct);
    ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct); // RGT; M1: everything
}
```

- **M1–M2 fallback** (before RGT): permissions starting with `config.` or `admin.` require
  `adm=true`, and so do the command supervision permissions `commands.viewAll`,
  `commands.cancelAny` and `commands.approve` (as the CMD fallback authorizer, CMD §11; T2.04);
  other permissions require authentication only. `GetVisibleScopeAsync` returns
  "everything".
- **M3+**: `IRightsEvaluator` (RGT) decides. Object-level checks (scopes) are done by the
  endpoint using `GetVisibleScopeAsync` (e.g. REG `DeviceQuery.Within`) — the filter checks only
  that the user holds the permission somewhere.
- Denied → 403 problem `common.forbidden` with arg `permission`.
- The registry reads follow the user's scope by default and give whole lists only with `?view=configuration`
  (REG §11). After `Resync("rightsChanged")` or `Resync("common.forbidden")` a client reads again what it holds
  from REST, once per change, not once per subscription.

### 5.3 Client kind rule for configuration

`ConfigurationEndpoint()` returns 403 `api.client_kind.not_allowed` (args `required: desktop`)
when the token's `ck` is not `desktop`, before the body is read. Every POST, PUT, PATCH and DELETE with a `config.*` permission has the mark (API-I-027). This enforces "no configuration from the web or mobile
clients" on the server, independent of UI bundles. A refused change (POST, PUT, PATCH, DELETE) goes to the audit as
`config.changeRefused` (Denied, Sensitive; method and route), through the hook `IRefusedRequestAudit` that AUD implements;
a refused read does not.

### 5.4 Results to HTTP

`HttpResults.From(Result<T> r, Func<T, IResult> onSuccess)` maps errors by `ErrorKind`
(README §6.2) into problem details:

```json
{ "type": "https://watchpoint.dev/errors/<code>", "title": "<code>", "status": 404,
  "code": "registry.device.not_found", "messageKey": "errors.registry.device.not_found",
  "args": { "id": "…" }, "errors": [ { "path": "/settings/port", "code": "common.value.out_of_range", "args": { "min": 1, "max": 65535 } } ],
  "traceId": "00-…" }
```

`title` is the code (clients translate via `messageKey`); `DeveloperDetail` never serialised.
`common.version.conflict` always maps to 412 (whatever kind a module gave it), `common.version.required` to 428 and
`api.request.too_large` to 413. A node that starts or stops answers 503 `api.node.not_ready` with `Retry-After`
(HST §6.1): nothing of the request was done.

### 5.5 Idempotency

- Header `Idempotency-Key` (1–64 chars, `[A-Za-z0-9_-]`) on endpoints marked `.Idempotent()`.
- Store `wp_api.idempotency(key, user_id, method, route, body_sha256, status, response_body bytea,
  response_headers jsonb, created_at)`, PK (user_id, key), retention 24 h (purged hourly).
- Same key, same body hash → stored response replayed with header `Idempotent-Replayed: true`.
  Same key, different body → 422 `api.idempotency.mismatch`. Concurrent duplicate while the first
  is running → 409 `api.idempotency.in_progress`.
- An answer that says "nothing was done, send it again" (`….write.busy`, STO §7.5) is not stored: the same key then runs the request.
- When the database went away while the request ran (`LostConnection`, STO §7.5), the write may be there: the answer `500` is stored, and the same key gets it again. When not even that can be
  stored, the key stays "in progress" (#1066). The same holds when the handler had ended and only its answer could not be made or stored. Any other failure frees the key.
- **A client that goes away ends nothing** (#1068). The body is read as a whole before the key is taken: what did not arrive completely is no work begun. From then on the request runs to its end, the
  answer is stored for the same key, and only sending it is left out. `HttpContext.RequestAborted` and the `CancellationToken` of the handler therefore do not tell on these endpoints that the client is
  gone; they end the work only when the connection is gone **and** the node stops. Then the write may be there, and the key gets `500` as above. The limits of time of the database stay.
- Endpoints marked `.Repeatable()` (actions on alarms; cancel, approve and reject of commands) store nothing and work without the database: `HttpContext.OperationId()` makes one id of user, method,
  path and key, and what runs the request does nothing twice for it (PIP §8.3). A repeat is recognised for 10 min; another body is another action.
- Both are marked `x-wp-idempotent` in the OpenAPI document.

### 5.6 Long-running operations

Endpoints that may take longer than a few seconds (discovery, imports, exports, report
generation) return `202 Accepted` with `{ "jobId": "…", "status": "running" }` and `Location:
/api/v1/jobs/{id}`. Jobs (`IJobRegistry` in this module): status `running | succeeded | failed |
cancelled`, progress (0–100 + message key), result (JSON or file id), the error (code, message key, `args`); retained 24 h;
`DELETE /api/v1/jobs/{id}` cancels. Progress also pushed on live topic `jobs`.

### 5.7 OpenAPI

- Document generated with `Microsoft.AspNetCore.OpenApi` at `/openapi/v1.json` (Development
  only at runtime). CI exports it (`dotnet run --project tools/export-openapi`) to
  `src/ui/packages/api-client/openapi/v1.json`; the UI client is generated from it; CI fails if the
  committed file differs from the generated one (`API-I-015`).
- Every endpoint has an operation id `<Tag>_<Verb><Noun>` (e.g. `Devices_ListDevices`), summary,
  response types, problem responses, permission (`x-wp-permission`), `x-wp-config`.
- **Every endpoint names each good answer**: `Produces<T>()` with a named type, `Produces(204)` (or 202) for one without a body. The interface takes its types from
  there, so nobody writes them by hand (API-I-030, with the exceptions in `AnswersToName`: files, images and redirects). An answer of several kinds (a sign-in: the
  tokens, or the `next` step) is one type with its kinds (`JsonPolymorphic`), so the document lists them. What a converter writes as a text (ids, dates, durations, paths, versions: `ApiTextType`) is a string in the document; a `WpValue` is `{ k, v }`;
  a type that is written as another object (a JSON schema: `ApiObjectType`) is an object with any fields.
- **What the interface writes by hand is true too**: `pnpm run typecheck` compares every answer type of the two UIs that is written by hand with the generated one
  (`tools/answer-types/compare.mts`, API-U-112) and fails on a name that is not sent, another kind, or a null or a missing field that the type does not know. What
  may differ is a list there, each with its reason, that only gets shorter. New code takes the generated types (`Schemas['…']` of `@watchpoint/api-client`).
- **What is named is true**: every test host of the API compares each JSON answer with the named type (`Watchpoint.Testing.Api`): a field the type does not have, one that
  is missing, a null where the type says never, or another status. The answer becomes a 500 that says what differs, so the test that asked fails (API-U-110). A test
  project that hosts the API compiles `Module/AnswerTypesModule.cs`; nothing else switches it on.

## 6. System endpoints (owned by API)

| Method and path | Auth | Response |
|---|---|---|
| `GET /api/v1/system/info` | anonymous | `{ product: "Watchpoint", version, apiVersion: "1.0", liveProtocol: 1, siteName, nodeId, nodeName, environment, features: [...], supportedCultures: ["en","fr","ar"], time: "…" }` (features = enabled modules; `webSsoOnly: true` when the web client has no password sign-in, WEB §7); `appearance: { skin, colours? }` is the look of the site, with its own colours as they are published (REG §4), absent when it is the standard one |
| `GET /api/v1/system/ca` | anonymous | SEC §7 CA certificate PEM + SHA-256 fingerprint |
| `GET /api/v1/system/nodes` | authenticated | Node list (M1: one) for client failover (CLU later) |
| `GET /api/v1/jobs/{id}`, `DELETE /api/v1/jobs/{id}` | owner or administrator | §5.6 |

## 7. M1 endpoint inventory (implemented by their modules with this framework)

| Module | Endpoints | Mapped before T1.19 |
|---|---|---|
| IDN | auth (sign-in, refresh, sign-out, change-password, me), users, sessions | No |
| MOD | types, capabilities, i18n bundles, symbols | No (MOD-I-003/004 test `ITypeResources` until T1.19) |
| REG | site, locations, tags, tag families, servers, devices, children, links, discovered items, registry batch, device patch | No |
| STA | device state, state batch, states query, aggregates | No |
| IRT | packages, connections and their actions | Packages only (T1.15, `PackageEndpoints`, without the permission filter; the POSTs in Development only, IRT §10); connections with T1.16 |
| API | system, jobs | No (host health endpoints `/health/*`, `/metrics` are HST §6) |

M3 adds the workstation endpoints (enrolment codes, enrol, desktop mTLS sign-in, kiosk exit check, list, revoke):
contract in [DSK §11.1](DSK-desktop-shell.md#111-contract-t316-shell-side-node-side-t316b), node side in T3.16b
(`WorkstationEndpoints`, IDN §12.1). The mTLS listener (HST §4.1 `Http:DesktopSignIn:Port`) serves
`POST /api/v1/auth/desktop/sign-in` only (any other path → 404 there), and that endpoint answers 404 on every other
listener. Kestrel requires a client certificate on that listener and leaves its check to IDN, so that a refused
certificate gets the `401` problem rather than a failed handshake. `enroll` and `kiosk-exit-check` share the sign-in
rate limit (IDN §7.1) on top of the anonymous one.

T1.19 moved the early endpoints onto the permission filter and problem details. As built for IDN: sign-in, refresh,
sign-out, change-password, me, MFA verify and TOTP enrolment, sessions (list, revoke) and user reads; user changes,
self-service MFA, step-up and lockout endpoints come with their IDN tasks.

## 8. Live hub (T1.20)

### 8.1 Connection

- SignalR hub at `/hub/v1`, transports WebSocket (preferred), Server-Sent Events and long
  polling (automatic fallback), **MessagePack** protocol (JSON allowed for debugging in
  Development). Server-Sent Events cannot carry a binary protocol (a SignalR transport
  limitation, not configurable), so a client that falls back to it must negotiate JSON; in
  Production, where only MessagePack is accepted (`Live:AllowJsonProtocol` false, §9), such a
  client cannot connect over Server-Sent Events at all and falls back to long polling instead.
  <!-- docs-mismatch (T1.20): this file previously described SSE fallback as unconditional; it
  is not, for the reason above. Flagged rather than changing Live:AllowJsonProtocol's default,
  which is a product decision outside this task. -->
- Authentication: access token at negotiate/connect (`access_token` query, standard for
  SignalR WebSockets). The connection is bound to the session.
- Token lifetime: the client calls `RenewToken(accessToken)` before expiry (recommended at 80 %
  of lifetime). If the token expires without renewal, the server sends `Closing("tokenExpired")`
  after a 60 s grace and closes.
- Keep-alive 15 s; client timeout 30 s.
- Protocol version: the client passes `?v=1`; unsupported → connection refused with HTTP 400
  `api.live.protocol_unsupported`.

### 8.2 Client → server methods

```csharp
public interface ILiveHubServer
{
    Task<SubscribeResult> Subscribe(SubscriptionRequest request);
    Task<SubscribeResult> UpdateSubscription(string subscriptionId, SubscriptionRequest request);  // e.g. viewport change
    Task Unsubscribe(string subscriptionId);
    Task RenewToken(string accessToken);
    Task<long> Ping(long clientTime);          // returns server time (ms) for clock offset display
}

public sealed record SubscriptionRequest(string Topic, JsonElement Filter, long? ResumeFrom /* last sequence seen */,
    string? ClientSubscriptionId, string? FeedEpoch /* the epoch ResumeFrom belongs to (§8.4) */);
public sealed record SubscribeResult(string SubscriptionId, bool Resumed, long Sequence, Error? Error,
    string FeedEpoch /* the serving process's sequence domain; empty when refused */);
```

A method refuses a call with a `HubException` whose message is the error code. That is expected (a person signs out while the page
still subscribes), so it is written as event 2037 at Debug and the error that SignalR writes for it is left out. Every other
exception of a hub method, also a `HubException` without a code, stays an error in the log.

### 8.3 Server → client messages

```csharp
public interface ILiveHubClient
{
    Task Snapshot(SnapshotMessage message);    // sent after Subscribe (unless resumed), possibly in chunks
    Task Delta(DeltaMessage message);
    Task Resync(ResyncMessage message);        // client must drop local state of the subscription; a new Snapshot follows
    Task Notice(NoticeMessage message);        // system notices: maintenance, licence banners, session warnings
    Task Closing(ClosingMessage message);      // the server is about to close: reason code
}

public sealed record SnapshotMessage(string SubscriptionId, long Sequence, int Chunk, int ChunkCount, ReadOnlyMemory<byte> ItemsMsgPack);
public sealed record DeltaMessage(string SubscriptionId, long Sequence, ReadOnlyMemory<byte> ItemsMsgPack);
public sealed record ResyncMessage(string SubscriptionId, string Reason /* overflow | rightsChanged | filterInvalidated | sequenceGap | common.forbidden */);
public sealed record NoticeMessage(string Code, IReadOnlyDictionary<string, object?> Args, string Severity);
public sealed record ClosingMessage(string Reason /* sessionRevoked | signedInElsewhere | networkNotAllowed | tokenExpired | maintenance | overloaded | shutdown */);
```

Items are topic-specific DTOs serialised with MessagePack (contractless resolver disabled;
generated formatters) — schemas listed per topic (§8.5) and exported as TypeScript types.

### 8.4 Sequences and resume

- Each topic defines the meaning of `Sequence`: for `devices` and `aggregates` it is the STA
  change-feed sequence (STA §6.5; not the event-log sequence: one domain for the snapshot stamp,
  the deltas and `ResumeFrom`, kept above any earlier process's values across restarts); for `alarms`/`events`/`commands` (M2) the log sequence of the
  record; for `connections`/`system`/`jobs` a per-node counter (resume not supported: always
  snapshot).
- **Feed epoch** (T9.02, CLU §7): these sequences belong to one server process — in a cluster each node has its own change
  feed (it holds the state of every partition, STA §8.5, but numbers the changes on its own). Every accepted `Subscribe`/`UpdateSubscription` result carries the
  process's `FeedEpoch` (random per process start); the client keeps it with the subscription and sends it back with
  `ResumeFrom`. A `ResumeFrom` without an epoch, or with another one (another node after a failover, a restarted process),
  is ignored: snapshot, `Resumed=false` — never a resume against an unrelated sequence range. Continuous resume across
  nodes is not provided: the client gets a snapshot of the other node.
- `ResumeFrom` given with the current epoch and the topic can serve changes since that sequence (STA
  `GetChangesSince`) → `Resumed=true`, then deltas; otherwise snapshot.
- Deltas of one subscription are delivered **in sequence order**; the client ignores deltas with a
  sequence ≤ the last one applied. A delta that is ignored is never sent again, so **every topic** follows these rules
  (T1.25d for `devices` and `aggregates`, T1.25e for the others):
  - **Number and queue in one step.** A change takes its sequence and enters the delivery queue under one short lock
    (`LiveFanout<T>`); one thread at a time delivers, outside that lock. Taking a sequence first and sending afterwards
    lets a later change overtake: the earlier one is lost. No client is called, no database read and no lock held on the
    thread that made the change (an alarm partition worker, a connector) beyond that step.
  - **Publish after the data changed**, so that a snapshot stamped with the last sequence holds every change up to it.
  - Items that change together under one sequence (a location and its parents) are sent as **one** delta with several
    items (`ILiveDeltaBatch`), never as several deltas with the same sequence.
  - The client takes the sequence of a snapshot as its position, also for the snapshot of the items a new filter added.
    For `devices` and `aggregates` that snapshot carries the sequence of the last change the subscription delivered, not
    the last one of the feed: a change of another item may be numbered but still on its way.
  - A change is sent once per subscription, also when it happens while the subscription resumes or reads its snapshot.
  - A snapshot and a delta are queued in the order their states were read, so an older state never replaces a newer one.
  - A new filter reaches the client as a change of its own: a complete snapshot (`connections`, `hosts`, `jobs`,
    `commands`, `commandGroups`, `drafts`), or for `alarms` one delta under a new sequence with every removed alarm,
    then, when the filter adds some, a complete snapshot. Never as deltas under a sequence already used.
  - What the subscriber may see is read when the message is sent (`alarms`, `approvals`, `commands`, `commandGroups`,
    `drafts`), so a right taken away also stops the changes already queued.
  - When the announcement of a change can hold an older state than the data (`jobs`, `hosts`: announced outside the lock of
    the item), the change carries the id and the state is read when the delta is sent.
  - Data restored by a recovery (failover, start) also reaches the lists already open (T1.25g): `commands`, `approvals` and
    `commandGroups` publish every change it makes (CMD §11); `alarms` sends one fresh snapshot when it is complete (ALM §9).
    `devices` publishes the replayed records and every `ServerUnavailable` recomputed at the end (STA §8.2); the stored
    snapshot is read at start only, before a client can open a list. `events` sends no replayed record.
- **How a topic does it**: it owns a `LiveFeed<T>` and calls `Publish` for every change; its subscription derives from
  `LiveSubscription<T>` and only says what the snapshot holds (`ReadSnapshotAsync`) and what a change means for the
  subscriber (`DeliverAsync`, at most one delta, or `SendFreshSnapshotAsync` when the change does not say which items it touched). The base keeps the rules: a task per subscription, snapshots, filter
  changes and deltas in turn, nothing sent twice. A subscription more than 10,000 changes behind, or one that fails to
  deliver a change (event 2015), gets `Resync("sequenceGap")` and a fresh snapshot. While that snapshot
  cannot be read it is asked again after 1, 2, 4… 60 s, or with the next change. ARCH-14 (TST §6) refuses a subscription
  that implements `ILiveSubscription` itself; `devices` and `aggregates` (resume, recount per batch; STA §6.5) and `events`
  (one sequence per subscription) keep the rules in their own way.
- **Out-of-order deltas** (T1.25d): a delta at or below the sequence of the last **snapshot** is normal and ignored. A
  delta at or below the last applied **delta** was overtaken on its way: its content is lost, so the client subscribes
  again with the same id and no `ResumeFrom` and gets a fresh snapshot. What is shown stays until that snapshot replaces it.
  One request at a time per subscription, with the back-off of the reconnect policy (0, 2, 5, 10, 30 s; starts again after
  60 s without a fault); a failed request is repeated the same way. When the connection drops first, the reconnect asks for
  a snapshot instead of resuming. Each request is logged to the console and counted in `LiveClient.outOfOrderResyncs`.
  This protects the client from a server fault; a topic must still keep its deltas in order.

### 8.5 Topics (M1)

| Topic | Filter | Snapshot items | Delta items | Limits |
|---|---|---|---|---|
| `devices` | `{ "ids": [...] }` (≤ 2,000) **or** `{ "query": <REG DeviceQuery JSON> }` (result ≤ 5,000 devices; above → `api.live.too_many_devices`) | `DeviceStateDto` (STA §7.1 shape, plus `displayName`) | `DeviceStateDeltaDto { id, seq, changed: { path: PropertyStateDto }, health?, overall?, serverUnavailable?, updatedAt? }`; `updatedAt` is when the state last changed (STA §7.1), missing from a node of an older version; `serverUnavailable` comes with every change of the health, the availability or the overall state, also when the overall state stays the same (unknown, disabled, maintenance) | 20 `devices` subscriptions per connection |
| `aggregates` | `{ "scopes": [{ kind, id }] }` (≤ 500) | `AggregateDto { scope, total, byState }` | same (only changed scopes, all of one change in one delta) | counts within the user's rights (STA §6.4); while a scope is only partly visible, deltas at most once a second; after a change of rights the snapshot is counted anew at once; a count that fails sends nothing and is made again with the next change or after a second (API-U-086) |
| `connections` | `{}` or `{ "ids": [...] }` | `ConnectionStatusDto` | same | config permission |
| `system` | `{}` | node info, maintenance status, licence banner (its code; the date it is about; while it is for the holders of a permission only, LIC §11, the others get neither), alert (`drainedAlone`, CLU §10; `eventLogFull`, `eventLogNotWriting`, HST §7.5) | changes | always available |
| `jobs` | `{ "ids": [...] }` | job status | progress changes | own jobs |
| `synoptics` | `{}` or `{ "ids": [...] }` (≤ 20) | `{ id, version, view?, removed }` (SYN §7.4) | same, all of one change in one delta | only plans the caller may open; 10 subscriptions per connection |
| `popups` | `{}` | `{ kind, id, occasion, removed, restored }`: what is open on the screens of the caller (UIO §9.2) | same, all of one change in one delta | no permission: each source says what the caller gets, asked again with every message and every 30 s; the first change at once, then at most one message a second |
| `automationRuns` | `{}` | `{ id, automationId, status, at }` (AUT §10): the runs that are not over; `status` requested, queued, running, held | same, one run; also `ended` | `automations.view` on the whole place of the automation, asked with every item |
| `automationTasks` | `{}` | `{ run, number, open }` (AUT §7.4): the open questions for the caller | same, all of one change in one delta; `open: false` when it is over | `automations.answer`; only the questions the caller may answer |
| `videoExports` | `{}` | `{ id, state, progress, fileId?, error? }` (VID §10) | same | needs `video.export`; the caller's own, the last 50 first, and those they may approve |

What comes up on a screen has one topic for all modules: a module registers an `ILivePopupSource` (`Kind`, `Changed`, `OpenFor(user, id?)`) and keeps the list of what is open;
the topic `popups` asks it for each session. `kind` is the module's (`alarm`, `automation`: AUT §7.9), `id` what it is about, `occasion` why it came up, the same on every node; `restored` = older than the
start of the node. A source that fails for one person, or whose rights cannot be read, holds back nobody else. The data itself comes from the topic or the endpoint of its kind.

Modules add topics (M2: `alarms`, `events`, `commands`) through:

```csharp
public interface ILiveTopic
{
    string Name { get; }
    PermissionCode Permission { get; }
    ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct);
    bool Coalescable { get; }            // true: deltas keyed by item id can replace pending ones
    IReadOnlyList<Type> ItemTypes { get; } // every item type sent; each has a MessagePack form, the hub refuses others
    bool FiltersByRights { get; }        // false (default): the hub ends the subscription when Permission is lost
}
public interface ILiveSubscription : IAsyncDisposable
{
    ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct);       // sends snapshot or resumes
    ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct);
}
public interface ILiveSink
{
    void Snapshot(long sequence, IReadOnlyList<object> items, bool last);
    void Delta(long sequence, object item, string? coalesceKey);       // coalesceKey e.g. device id
    void Resync(string reason);
}
```

A connection that ends, or a node that stops, while `Subscribe`, `UpdateSubscription` or `Unsubscribe` runs is no error:
the method ends quietly and leaves no subscription behind. Any other failure, also a cancellation of something else, is logged.

### 8.6 Outbound queue, coalescing, overload

- One `OutboundQueue` per connection: ordered queue of pending messages; for coalescable topics,
  a pending delta with the same `(subscriptionId, coalesceKey)` is **merged** (changed properties
  union, latest values win) instead of enqueued twice.
- Send loop writes to SignalR; message rate limit 500 messages/s per connection (excess stays
  queued and is coalesced).
- Queue length > 10,000 messages: coalescable subscriptions get `Resync("overflow")` (their pending
  deltas dropped). Between the drop and that resync nothing of the subscription is sent: a later delta would take the
  client's position past changes it never got, and a reconnect would resume from there; if non-coalescable messages alone exceed 10,000 → `Closing("overloaded")` (the
  client reconnects and resumes or resyncs).
- **A resync that fails** (after an overflow, a change of rights, or a change of the filter that failed) is asked again after
  1, 2, 4… 60 s until the snapshot is sent: the resync may have left the client with nothing. A newer cause takes over.
- **Rights changes** (RGT event `rights.changed` for a user) → all subscriptions of that user's
  connections re-validated: filters re-resolved with the new visible scope → `Resync("rightsChanged")`. The resync is sent before the new data is read: when that
  read fails, the client holds nothing and the snapshot follows with a later attempt. Nothing of an earlier `devices` set
  is delivered until it is resolved with the new rights; a query that no longer resolves then keeps the devices of the old
  set that are still visible.
- **Permission lost** (topics with a `Permission` that do not filter by rights: `connections`, `hosts`, `health`): a
  user who no longer holds it gets `Resync("common.forbidden")`, the code a new `Subscribe` is refused with, and the
  subscription is over: nothing follows, and `UpdateSubscription` answers `api.live.subscription_unknown`. Checked on
  `rights.changed` (also published when a schedule begins or ends, RGT §6) and, as a safety net, every second. The client drops its state,
  shows that access ended and does not subscribe again by itself; a new `Subscribe` works once the right is back. A new
  topic gets this by declaring its `Permission`; one that filters by rights says so (`ILiveTopic.FiltersByRights`).
- **Session revoked** (on another node: seen within about 2 s, IDN §6.2) → `Closing("sessionRevoked")` then close; `signedInElsewhere` when a newer web
  session of the same person took its place (WEB §7).
- **Network not allowed**: a request of a web session from another network (WEB §7) → `Closing("networkNotAllowed")`; the session goes on.
- **Closing** (every reason): the message goes ahead of everything else, and the connection is cut 250 ms after the decision to
  close it. Cut at once, a loaded node loses the reason now and then (T3.17: about 2 of 1,000 under load, none with the delay), and the client reconnects instead of
  showing why. The cut waits for nothing else: a client that does not read holds up every send, the closing message included, and is
  cut at the same moment. Meanwhile the hub refuses its calls (`api.live.connection_closed`).
- **Maintenance** (MNT, M3) → `Closing("maintenance")` for the sessions that do not keep access (MNT §5.1).
- Shutdown → `Closing("shutdown")`.

### 8.7 Live limits

| Limit | Value | Error |
|---|---|---|
| Connections per session | 4 | `api.live.too_many_connections` |
| Subscriptions per connection | 50 | `api.live.too_many_subscriptions` |
| Devices per `devices` subscription | 2,000 ids / 5,000 by query | `api.live.too_many_devices` |
| Unknown topic | — | `api.live.topic_unknown` |
| Invalid filter | — | `api.live.filter_invalid` (field errors) |
| Unknown subscription id (update) | — | `api.live.subscription_unknown` (NotFound, arg `id`) |

### 8.8 Implementation notes (T1.20)

- Topics are contributed by the module that owns the data through `ILiveTopic` and derive their subscription from `LiveSubscription<T>` (§8.4) (registered with `AddLiveTopic<T>`); the API never references domain modules. `system` and `jobs` live in the API; `devices` and `aggregates` in State; `connections` (permission `config.integrations.view`) in Integrations.
- A merged (coalesced) delta moves to the tail of the outbound queue so sequence order is preserved. When only non-coalescable messages overflow the queue the connection is closed with `Closing("overloaded")`; otherwise the subscription gets `Resync("overflow")`.
- Resume uses the State change feed (`IStateChangeFeed.GetChangesSince`); when the ring no longer covers `ResumeFrom` the server sends a fresh snapshot (`Resumed = false`).
- Rights changes and session revocation reach the hub through `IRightsChangedSink` / `ISessionEventSink` (`Closing("sessionRevoked")`).
- Integration tests API-I-016…025 run against the dev seed (20 doors) with scaled loads and durations (50 connections for 20 s, token renewal repeated every 5 s); they need Docker and run in CI only.

## 9. Settings

| Key | Default |
|---|---|
| `Http:TrustedProxies` | empty |
| `Api:RateLimits:*` | §4.2 |
| `Api:MaxBodyBytes` | 10 MB |
| `Live:OutboundQueueMax` | 10000 |
| `Live:MessagesPerSecond` | 500 |
| `Live:TokenExpiryGrace` | `PT60S` |
| `Live:AllowJsonProtocol` | false (true in Development) |

## 10. Errors, observability, security

| Code | Kind |
|---|---|
| `api.client_kind.not_allowed` | Forbidden |
| `common.version.required` | PreconditionFailed (428) |
| `api.idempotency.mismatch` / `in_progress` | Unprocessable / Conflict |
| `api.idempotency.key_invalid` | Validation (key not 1–64 of `[A-Za-z0-9_-]`) |
| `api.request.invalid` | Validation (malformed body, JSON depth > 32, wrong parameter type) |
| `api.request.too_large` | 413 (args `max`) |
| `api.job.not_found` | NotFound |
| `api.node.not_ready` | Unavailable (the node starts or stops, HST §6.1) |
| `api.live.protocol_unsupported` / `topic_unknown` / `filter_invalid` / `too_many_connections` / `too_many_subscriptions` / `too_many_devices` | Validation / Conflict |
| `api.live.subscription_unknown` (arg `id`) | NotFound |

| EventId | Level | Message |
|---|---|---|
| 2001 | Error | Unhandled exception for {Method} {Route} trace {TraceId} |
| 2003 | Warning | A request without sign-in had a body over the limit and was refused (at most once a minute) |
| 2002 | Information/Debug | {Method} {Route} → {Status} in {DurationMs} ms (user {UserId}) |
| 2010 | Information | Live connection {ConnectionId} opened for session {SessionId} ({ClientKind}) |
| 2011 | Information | Live connection {ConnectionId} closed: {Reason} |
| 2012 | Warning | Live connection {ConnectionId} overflowed: {Pending} pending |
| 2013 | Warning | Live connection {ConnectionId} closed as overloaded |
| 2014 | Warning | Live connection {ConnectionId} failed in {Operation} |
| 2015 | Warning | Live subscription {SubscriptionId} to {Topic} could not deliver a change; it gets a fresh snapshot |
| 2016 | Warning | Live subscription {SubscriptionId} to {Topic} sent no resync after an overflow; it is asked again |
| 2030 | Information | Advertising node {NodeName} on the local network (_watchpoint._tcp, port {Port}) (site discovery, DSK §10) |
| 2031 | Warning | Site discovery disabled: the multicast DNS socket cannot be opened |
| 2032 | Information | Site discovery not advertised: the node listens on loopback only |
| 2033 | Debug | Site discovery: a multicast DNS answer could not be sent |
| 2034 | Warning | Site discovery: the multicast DNS socket cannot receive; it is opened again |
| 2035 | Debug | Site discovery: the multicast DNS socket cannot be opened again yet |
| 2036 | Debug | Site discovery: a datagram could not be handled |
| 2037 | Debug | Live connection {ConnectionId}: call of {Method} refused with {Code} |
| 2038 | Warning | {Method} {Route} was not completed: the database ended the write because of another one (trace {TraceId}) (STO §7.5) |
| 2039 | Error | Job {Kind} {JobId} failed, with the exception; its owner sees `common.internal` only |

Metrics (`Watchpoint.Api`): `watchpoint.api.requests` (counter by `route`, `status`),
`watchpoint.api.request.duration` (histogram by `route`), `watchpoint.api.live.connections`
(gauge by `clientKind`), `watchpoint.api.live.subscriptions` (gauge by `topic`),
`watchpoint.api.live.messages` (counter by `topic`, `kind`), `watchpoint.api.live.queue`
(histogram of queue length), `watchpoint.api.live.resyncs` (counter by `reason`).

Security: tokens never logged (query string scrubbing tested; the host keeps the ASP.NET Core categories
`Microsoft.AspNetCore.Hosting.Diagnostics` and `Microsoft.AspNetCore.Routing`, which log raw paths and query strings, at
Warning); no CORS; strict JSON parsing;
per-object authorisation responsibility documented per endpoint; problem details never contain
stack traces.

## 11. Tests

Unit: `tests/service/Watchpoint.Api.Tests` (WebApplicationFactory with fake modules).
Integration: `Watchpoint.IntegrationTests/Api` (full host with PostgreSQL, NATS, simulator).

| Id | Layer | Test |
|---|---|---|
| API-U-001 | U | Result mapping for every ErrorKind to status codes |
| API-U-002 | U | Problem details shape (code, messageKey, args, errors, traceId); no DeveloperDetail |
| API-U-003 | U | Unhandled exception → 500 `common.internal`, logged with trace id |
| API-U-004 | U | Request log contains route template, never query `access_token` or body |
| API-U-005 | U | Anonymous endpoint without `AllowAnonymous` rejected at startup (convention check) |
| API-U-006 | U | Missing/invalid/expired token → 401 with `identity.token.*` code |
| API-U-007 | U | Revoked session token → 401 `identity.token.revoked` |
| API-U-008 | U | M1 permission fallback: `config.*` requires admin; `operate.*` authenticated |
| API-U-009 | U | Permission filter uses RGT when registered (M3 swap) |
| API-U-010 | U | Configuration endpoint from `web` or `mobile` token → 403 `api.client_kind.not_allowed` |
| API-U-011 | U | Versioned PATCH without If-Match → 428 `common.version.required` |
| API-U-012 | U | ETag written on GET of versioned resource; stale If-Match → 412 |
| API-U-013 | U | Idempotency replay returns stored response with header |
| API-U-014 | U | Idempotency key reuse with different body → 422 |
| API-U-015 | U | Concurrent duplicate → 409 in progress |
| API-U-016 | U | Idempotency records purged after 24 h (TestClock) |
| API-U-017 | U | Paging binding: limit bounds, cursor validation, sort parsing errors |
| API-U-018 | U | Rate limits: anonymous and authenticated policies with Retry-After |
| API-U-019 | U | Heavy policy concurrency 2 + queue 4 → 7th request 429 |
| API-U-020 | U | Body size limit → 413 |
| API-U-021 | U | JSON depth 33 → 400 |
| API-U-022 | U | Jobs: 202 + Location; status transitions; cancel |
| API-U-023 | U | Jobs visible only to owner or admin |
| API-U-024 | U | System info anonymous and contains no secrets |
| API-U-025 | U | Session touch called once per request (throttling delegated to IDN) |
| API-U-026 | U | Forwarded headers ignored unless trusted proxies configured |
| API-U-027 | U | No HSTS unless it was switched on (WEB §7) |
| API-U-028 | U | Compression for large JSON responses |
| API-U-029 | U | Operation ids unique and follow naming rule |
| API-U-030 | U | Every endpoint has RequirePermission or AllowAnonymous (reflection over endpoint metadata) |
| API-U-075 | U | Without sign-in a body over 64 KiB → 413, on open and on protected endpoints, logged once |
| API-U-076 | U | No endpoint of the host takes more than 64 KiB without sign-in, connectors' callbacks apart |
| API-U-031 | U | Hub refuses unsupported protocol version |
| API-U-032 | U | Hub connection bound to session; 5th connection for same session refused |
| API-U-033 | U | RenewToken extends connection; expiry without renewal → Closing("tokenExpired") after grace (TestClock) |
| API-U-034 | U | Subscribe unknown topic → error result |
| API-U-035 | U | Invalid filter → field errors |
| API-U-036 | U | Subscription limit 50 |
| API-U-037 | U | Devices topic: ids snapshot then deltas in sequence order |
| API-U-038 | U | Devices topic: query filter resolved via REG with visible scope |
| API-U-039 | U | Devices topic: > 5,000 matches → `too_many_devices` |
| API-U-040 | U | UpdateSubscription changes the set: removed devices stop, added devices snapshot |
| API-U-041 | U | Resume within ring → Resumed=true, no snapshot, missed deltas delivered |
| API-U-042 | U | Resume outside ring → snapshot |
| API-U-043 | U | Coalescing merges deltas of same device (union of paths, latest values) |
| API-U-044 | U | Non-coalescable messages kept in order |
| API-U-045 | U | Overflow → Resync for coalescable subscriptions |
| API-U-046 | U | Non-coalescable overflow → Closing("overloaded") |
| API-U-047 | U | Message rate limit 500/s holds excess and coalesces |
| API-U-048 | U | Rights changed → Resync("rightsChanged") with re-resolved filter |
| API-U-049 | U | Session revoked → Closing("sessionRevoked") |
| API-U-050 | U | Shutdown → Closing("shutdown") to all |
| API-U-051 | U | Aggregates topic snapshot and deltas only for changed scopes |
| API-U-052 | U | Connections topic requires config permission |
| API-U-053 | U | Jobs topic pushes progress |
| API-U-054 | U | System topic notices delivered |
| API-U-055 | U | MessagePack DTO round-trip for every item type (schema snapshot test) |
| API-U-056 | U | Workstation endpoints: permissions (`admin.workstations.view` / `manage`), body validation, enrol and revoke answers, kiosk exit check 204 / 403 (DSK §11.1) |
| API-U-057 | U | Desktop sign-in: 404 off the mTLS listener and for other paths on it; no or refused certificate → 401 `identity.signin.workstation_certificate_invalid`; accepted → sign-in answer with `wkv`, workstation id from the certificate; `/system/info` `desktopSignInPort` |
| API-U-058 | U | User endpoints (IDN §7.2): `config.users.view` / `edit`; full user JSON without secrets, detail `mfaEnrolled` and `ETag`; create `201` with `Location` and `ETag`; PATCH needs If-Match (`428`), maps fields, `null` → clear flags, refused fields → `400` paths; service refusals (`412`, `404`); delete `204` |
| API-U-059 | U | Password reset (`mustChange` default, empty → `/password`, policy errors), lockout state, unlock and MFA reset (`204`, unknown user `404`), permissions |
| API-U-060 | U | Sessions: own / `user=` / `all=true` (both → `/query/all`), `side` in each item, refusals forwarded; revoke reason forwarded, default `api`, over 500 characters → `/query/reason` |
| API-U-061 | U | Devices topic: server availability without a change of the overall state | Device in maintenance, server lost then back → deltas with `serverUnavailable` true, then false, no `overall`; the properties are `good` again |
| API-U-062 | U | A snapshot of added items does not outrank deltas on their way | Change of A numbered but not delivered, filter gains B (devices; aggregates; after a resume) → the delta of A has a greater sequence than the snapshot of B; a change an aggregates snapshot already holds sends nothing, newer counts go with their own change |
| API-U-063 | U | Items of one change travel in one delta | Location and parent change together → one delta with both scopes, pending ones merge per scope; a batch is one message on the wire |
| API-U-064 | U | User administration refusals: `identity.user.admin_required` (IDN U8/U9) → `403` for password, PATCH and DELETE; a `sessionPolicy` member of the wrong type → field `invalid_format`, a missing one → `required`; nothing written |
| API-U-065 | U | A change during the snapshot is not replaced by it (the topics of API-U-069, `commands`, `approvals`, `commandGroups`, `drafts`) | Snapshot held after its states were read, item changes → the client shows the new state |
| API-U-066 | U | A new filter reaches the client | Alarms outside the new filter leave in one delta that the client applies; a wider filter shows the added ones next to those already shown; drafts outside it leave with the snapshot |
| API-U-067 | U | Shared subscription | A delivery that fails (also by a cancellation that is not the subscription's own), or 10,000 changes missed → one resync with a fresh snapshot, later changes arrive; a snapshot that fails is asked again after 1, 2, 4… 60 s without any change; nothing after dispose, closing the subscription or its connection ends its task at once; producers never wait for a subscriber |
| API-U-068 | U | Rights at delivery (`commands`) | `commands.viewAll` taken away while a command of another user is queued → not sent; the resync drops the others' commands (`alarms`: ALM-U-157) |
| API-U-069 | U | Changes made together all reach the client (`alarms`, `connections`, `hosts`, `jobs`, `system`, `health`) | A second change while the first is on its way (alarms: 8 threads, 4 subscribers) → every delta applied, none ignored; a job announced with an older state is shown as it is now |
| API-U-070 | U | A removed grant ends the subscription (`connections`, `hosts`, `health`) | Grant removed, rights changed → `Resync("common.forbidden")`, nothing more |
| API-U-071 | U | A grant ended by its schedule ends the subscription (same topics) | The schedule ends without `rights.changed` → the same within a second |
| API-U-072 | U | A right gained back can be subscribed again | Refused with `common.forbidden` while lost, then snapshot and deltas |
| API-U-073 | U | A rights change that keeps the right resyncs | `Resync("rightsChanged")` and a new snapshot |
| API-U-074 | A | Every live topic states how it follows a lost right | A topic in none of the groups fails the test |
| API-U-080 | I | Devices follow a schedule | A grant's schedule begins and ends, no change of data → `rightsChanged` and a snapshot with the devices of that moment |
| API-U-081 | I | Aggregates are counted anew when the last right ends | The schedule of the only grant ends → `rightsChanged` and a snapshot of what is still visible (nothing) |
| API-U-082 | I | Aggregates resync when a schedule begins | `rightsChanged` and a new snapshot |
| API-U-086 | U | Aggregates count again after a failed read of the rights | Nothing sent from the old rights; a snapshot once the rights can be read |
| API-U-090 | U | Every type that a live topic sends can be serialized | For each `ILiveTopic` of the solution, every type of `ItemTypes`, and its members, has a MessagePack form |
| API-U-091 | U | A connection that ends while a subscription starts | Nothing is left: no subscription, listener or count; no error logged |
| API-U-092 | U | A connection that ends while a subscription is created | The same |
| API-U-093 | U | A connection that ends while a filter is changed | No error |
| API-U-094 | U | A cancellation that is not the end of the connection (a read that timed out) | Logged, `common.unavailable` |
| API-I-001 | I | Sign-in then GET devices with token through real host; step-up proof with the password, wrong password refused (T2.16) |
| API-I-002 | I | Device PATCH with ETag through real host |
| API-I-003 | I | Problem details for registry validation error with field paths |
| API-I-004 | I | Idempotency table persisted in PostgreSQL |
| API-I-005 | I | Discovery job through IRT returns 202 and completes |
| API-I-006 | I | Config endpoint refused for web client token |
| API-I-007 | I | Package upload 500 MB limit honoured (chunked test with 501 MB → 413) |
| API-I-008 | I | Rate limit with real middleware |
| API-I-009 | I | Token in hub query string not present in log files |
| API-I-010 | I | `/system/info`, `/system/ca` |
| API-I-011 | I | HTTPS with site certificate (SEC) |
| API-I-012 | I | Management port isolation (health/metrics) |
| API-I-013 | I | Concurrent clients (50) listing devices within latency target p95 < 100 ms |
| API-I-014 | I | Error codes have `errors.<code>` keys in en/fr/ar bundles (scan of registered codes vs UI bundles) |
| API-I-015 | I | OpenAPI document generated equals committed file |
| API-I-016 | I | Live: SignalR client (Microsoft.AspNetCore.SignalR.Client, MessagePack) subscribes to devices and receives simulator changes |
| API-I-017 | I | Live: WebSocket blocked → SSE fallback works |
| API-I-018 | I | Live: reconnect with ResumeFrom after 10 s network cut → missed deltas, no duplicates |
| API-I-019 | I | Live: node restart → client resubscribes; resume or snapshot correct |
| API-I-020 | I | Live: 50 connections × 2,000 devices with simulator stress → no overload closures; p95 field-to-client latency < 500 ms |
| API-I-021 | I | Live: slow client (reads paused) → Resync overflow, other clients unaffected |
| API-I-022 | I | Live: session revoked from admin API → client receives Closing then disconnect |
| API-I-023 | I | Live: token renewal over 30 minutes with 10-minute tokens |
| API-I-024 | I | Live: aggregates topic reflects simulator door forced in location counts |
| API-I-025 | I | Live: connections topic shows simulator stop/start transitions |
| API-I-026 | I | Host process: enrolment code → enrol with a CSR → sign in on the mTLS port with the certificate → `wkv=true`; the main port works without a client certificate and has no desktop sign-in path; the mTLS port refuses a handshake without one and serves nothing else; after revoke the certificate is refused |

## 12. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.19 | §4–§7, §9, §10 (REST parts) | API-U-001…API-U-030, API-U-075, API-U-076, API-I-001…API-I-015, REG-I-008, REG-I-010 |
| T1.20 | §8, §9, §10 (live parts) | API-U-031…API-U-055, API-I-016…API-I-025 |
| T3.16b | workstation endpoints and desktop mTLS listener (§7, DSK §11.1) | API-U-056, API-U-057, API-I-026 |
| T3.14 | user and session endpoints for the configuration UI (IDN §7.2) | API-U-058…API-U-060, API-U-064 |
| T1.25d | §8.4, §8.5 (`devices`, `aggregates`) | API-U-061…API-U-063 |
| T1.25e | §8.4, §8.5 (every other topic) | API-U-065…API-U-069, ARCH-14 |
