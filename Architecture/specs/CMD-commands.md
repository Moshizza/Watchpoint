# CMD — Commands

| | |
|---|---|
| Spec id | CMD |
| Projects | `src/service/Watchpoint.Commands` |
| Milestone | M2 |
| Tasks | T2.01 (§4–§6), T2.02 (§7–§8), T2.03 (§9–§10), T2.04 (§11) |
| Design docs | [Commands](../../docs/modules/commands.md) |

## 1. Purpose and scope

Typed commands from users, automations, scripts, alarm actions and federation links to
devices: validation, authorisation hooks, risk safeguards (confirmation, reason, step-up,
four-eyes), durable lifecycle in the event log, priority queues per connection, per-device
serialisation, dispatch to connectors, results, verification of the expected effect, group
commands, journal and live updates.

Not in scope: rights rules (RGT provides `ICommandAuthorizer`; until M3 a fallback applies),
UI (UIO §10), connector execution (IRT channel).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, MOD (definitions, risk, argument validation), REG (targets, selectors), STA (verification state, availability), PIP (records, subscriber, dispatcher), IRT (`IConnectionCommandChannel`), IDN (step-up tokens), STO (state snapshots) | API/UIO, ALM (actions), AUT, SCR, FED, HIS (history), RGT (authorizer) |

## 3. Project layout

```
Watchpoint.Commands/
├── Contracts/
│   ├── Command.cs, CommandState.cs, CommandIssuer.cs, CommandPriority.cs
│   ├── CommandRequest.cs              request, targets, CommandAccepted, AvailableCommand
│   ├── ICommandService.cs             request, cancel, approve, reject, query
│   ├── ICommandAuthorizer.cs          hook implemented by RGT (+ CommandAuthorization, CommandConstraints)
│   ├── CommandRecords.cs              record kinds and bodies
│   ├── CommandErrors.cs
│   ├── CommandListQuery.cs            filters of ICommandService.List (T2.04)
│   ├── CommandsEndpoints.cs           §11 REST endpoints and their DTOs (T2.04)
│   └── CommandLiveItems.cs            MessagePack items of the live topics (T2.04)
├── Internal/
│   ├── CommandValidator.cs            §5 steps 2–10, priority rules
│   ├── CommandService.cs              ICommandService: idempotency, records by operations, approvals, groups (T2.01 part)
│   ├── CommandOperations.cs           what is asked of the target's partition, and its handler at the owner (§6.2)
│   ├── CommandProcessor.cs            state machine applied per partition, approval expiry, 60 s retention
│   ├── CommandStateMachine.cs         allowed transitions
│   ├── CommandSubscriber.cs           IPartitionSubscriber (Order 200), delegates to the processor (+ verification, T2.03)
│   ├── PendingCommandStore.cs         per partition, snapshot kind "command"; PendingCommandSnapshot.cs
│   ├── CommandDirectory.cs            node-wide view: active commands, 24 h read cache, idempotency keys
│   ├── ClientKeyReader.cs, ClientKeyCoverage.cs   the keys of the last day from the log, and whether all are known (§8.2)
│   ├── ICommandPartitions.cs          posted work on the target's partition, waiting for the records to be applied
│   ├── FallbackCommandAuthorizer.cs   M2 rights before RGT; Seams.cs: step-up (IDN), connections (IRT)
│   ├── Dispatch/ConnectionDispatcher.cs, PriorityCommandQueue.cs, DeviceLocks.cs
│   ├── Groups/GroupCommandCoordinator.cs
│   ├── Verification/Verifier.cs
│   └── Live/CommandsTopic.cs, ApprovalsTopic.cs, CommandGroupsTopic.cs, LiveFilters.cs
├── CommandsModule.cs
└── CommandsLog.cs                     event ids 2400–2499
```

## 4. Model

```csharp
public enum CommandPriority { Critical = 0, High = 1, Normal = 2, Background = 3 }

public enum CommandState
{
    Requested, Rejected, AwaitingApproval, Queued, Dispatched, Succeeded, Failed, TimedOut,
    Expired, Cancelled, Verified, Unverified
}
// Terminal: Rejected, Failed, TimedOut, Expired, Cancelled, Verified, Unverified,
//           and Succeeded when the command has no expected effect.

public abstract record CommandIssuer
{
    public sealed record User(UserId UserId, SessionId SessionId, ClientKind ClientKind, string? WorkstationId) : CommandIssuer;
    public sealed record Automation(AutomationId AutomationId, AutomationRunId RunId, UserId IdentityId, bool LifeSafety = false) : CommandIssuer;
    public sealed record Script(ScriptId ScriptId, UserId IdentityId, ScriptRunId? RunId = null) : CommandIssuer;
    public sealed record AlarmAction(AlarmId AlarmId, AlarmRuleId RuleId, UserId IdentityId) : CommandIssuer;
    public sealed record Federation(FederationLinkId LinkId, string RemoteUser, UserId IdentityId) : CommandIssuer;
}

public sealed record Command
{
    public required CommandId Id { get; init; }
    public string? ClientCommandId { get; init; }            // idempotency key from the issuer (≤ 64 chars)
    public CommandId? GroupId { get; init; }
    public required DeviceId Target { get; init; }
    public required CommandPath Path { get; init; }           // "openable.open"
    public required IReadOnlyDictionary<string, WpValue> Arguments { get; init; }  // validated, defaults applied
    public required CommandIssuer Issuer { get; init; }
    public string? Reason { get; init; }
    public required Risk EffectiveRisk { get; init; }
    public required CommandPriority Priority { get; init; }
    public required TimeSpan Timeout { get; init; }
    public DateTimeOffset? NotBefore { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }   // default: RequestedAt + 5 min (+ approval window if four-eyes)
    public ExpectedEffect? Verification { get; init; }
    public CommandApproval? Approval { get; init; }
    public RecordCorrelation Correlation { get; init; } = new();
    public required CommandState State { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? QueuedAt { get; init; }
    public DateTimeOffset? DispatchedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? VerifiedAt { get; init; }
    public int Attempt { get; init; } = 1;
    public CommandFailure? Failure { get; init; }
}

public sealed record CommandApproval(UserId? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset RequestExpiresAt);
public sealed record CommandFailure(FailureCategory Category, string MessageKey, IReadOnlyDictionary<string, string?> Args,
    string? VendorCode);   // MessageKey: "errors.<code>" or a package key "packages.<id>.<key>"; Args as invariant-culture text
```

Every issuer exposes `Identity` (the user, or the identity an automation, script, alarm action or federation
link runs under): the authorizer evaluates it and idempotency keys belong to it. A rejected command (approval
refused or expired) carries its reason as `Failure` with category `RefusedBySystem` and key
`errors.commands.approval.rejected` (arg `reason`) or `errors.commands.approval.expired`.

Priority defaults: user commands `High`; commands of effective risk `Critical` or issued by a
fire/evacuation automation flagged `lifeSafety` → `Critical`; automations/scripts `Normal`;
housekeeping `Background`. Issuers may lower but only `commands.priority.critical` permission
holders and life-safety automations may raise to `Critical`. Federation users default to `High` like local users.
A raise that is not allowed (to `Critical` without the right, or any other raise above the default) is ignored:
the default applies, the request is not refused.

## 5. Request and validation (T2.01)

```csharp
public interface ICommandService
{
    Task<Result<CommandAccepted>> RequestAsync(CommandRequest request, CancellationToken ct);
    Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct);
    Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct);
    Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct);
    Result<Command> Get(CommandId id);                                   // active (in memory) or recent (24 h cache); else commands.command.not_found (after a restart: ended more than about a minute before → history only)
    Result<Page<Command>> List(CommandListQuery query, PageRequest page);  // active + recent (24 h), newest first (T2.04, §11)
    IReadOnlyList<AvailableCommand> GetAvailable(DeviceId device, CommandIssuer who);
}

// The rights hook (step 6), implemented by RGT (RGT §6.1); synchronous: RGT evaluates in memory.
public interface ICommandAuthorizer
{
    CommandAuthorization Authorize(CommandIssuer issuer, Device device, CommandDefinition command, Risk effectiveRisk,
        IReadOnlyDictionary<string, WpValue> arguments, DateTimeOffset now);
    bool CanApprove(UserId approver, Command command, DateTimeOffset now);   // commands.approve on the command's scope
}
public sealed record CommandAuthorization { bool Allowed; Error? Denial; CommandConstraints Constraints; }   // Allow(c) / Deny(error)
public sealed record CommandConstraints(bool ReasonRequired = false, bool StepUpRequired = false, bool ApprovalRequired = false,
    IReadOnlySet<ClientKind>? AllowedClientKinds = null, bool MayRaiseToCritical = false);

public sealed record CommandRequest(CommandTargetSpec Target, CommandPath Path, JsonElement Arguments,
    CommandIssuer Issuer, string? Reason, string? StepUpToken, string? ClientCommandId,
    CommandPriority? Priority, DateTimeOffset? NotBefore, TimeSpan? Timeout, RecordCorrelation? Correlation) { public bool AllOrNone { get; init; } }   // §10

// Waits for what this node reads from the log, whichever node runs the device (scripts, SCR §7).
public interface ICommandOutcomes
{
    Task<Command> UntilAsync(CommandId id, Func<Command, bool> until, CancellationToken ct);
    Task<CommandGroup> GroupUntilAsync(CommandId id, Func<CommandGroup, bool> until, CancellationToken ct);
}

public abstract record CommandTargetSpec
{
    public sealed record Device(DeviceId Id) : CommandTargetSpec;
    public sealed record Devices(IReadOnlyList<DeviceId> Ids) : CommandTargetSpec;             // ≤ 5,000 → group
    public sealed record Selector(DeviceQuery Query) : CommandTargetSpec;                       // resolved now → group
}

public sealed record CommandAccepted(CommandId Id, bool IsGroup, CommandState State, int TargetCount);

public sealed record AvailableCommand(CommandPath Path, ParameterSchema Parameters, Risk EffectiveRisk,
    bool RequiresReason, bool RequiresStepUp, bool RequiresApproval, bool Batchable);
```

Validation order (single target; group: per child, see §10). First failure → command
**Rejected** (a `command.rejected` record is still written for audit, except for idempotent
duplicates):

| # | Check | Error |
|---|---|---|
| 1 | Idempotency: `(issuer user/identity, ClientCommandId)` seen in the last 24 h → with the same content → return the existing command (no new record); with another content → refused (T2.03c) | `commands.key_reused` |
| 2 | Device exists, enabled, not orphaned | `commands.target.not_found` / `.disabled` / `.orphaned` |
| 3 | Command exists in the device type and capability not unsupported | `model.command.not_found` / `commands.not_supported` |
| 4 | Arguments valid (MOD `ValidateArguments`, defaults applied) | `model.value.*` field errors |
| 5 | Effective risk = max(definition risk, `riskByArgument`, site overrides by type/location/tag — configured in CFG, M3) | — |
| 6 | Authorisation: `ICommandAuthorizer.AuthorizeAsync(issuer, device, path, args, now)` → allowed + constraints (reason required, step-up required, approval required, client kinds allowed) | `common.forbidden`, `commands.outside_schedule`, `commands.client_kind_not_allowed` |
| 7 | Reason: required for `Critical`, and when constraints say so (≤ 500 chars) | `commands.reason.required` |
| 8 | Step-up: required for `Critical` when site setting `Commands:StepUpForCritical` (default true) or constraints say so; token validated by IDN, bound to the session, unused | `identity.stepup.required` / `.invalid` |
| 9 | Connection exists for the device's server (state is checked at dispatch, not here) | `commands.connection.missing` |
| 10 | Not expired; `NotBefore` ≤ now + 24 h | `commands.not_before.too_far` |

**M2 fallback authorizer** (before RGT): administrators may run everything (and raise to `Critical`);
other users may run `Normal` and `Sensitive` commands (judged on the effective risk); unknown or disabled
identities nothing; nobody needs approval; only administrators may approve; constraints: reason for Critical
(required by step 7 itself).

Notes on the checks (T2.01):

- Step 1 compares a hash of target, command, arguments as sent, reason, priority, not-before and timeout, not the step-up proof (T2.03c). The hash is
  in the command's record (`clientContent`), so a restart or a failover changes nothing. A command recorded without it, by an earlier version,
  keeps its key and is not compared. A key that a group holds is refused too, as far as this node has read the group records (§10).
- Step 1 needs the keys of the last day. A node that has just started reads them first: a request with a key it does not know waits up to 5 s, then
  `pipeline.operation.not_yet`: it did not run, and can be repeated (§8.2).
- Step 1 runs before validation and again, atomically, when the records are written; only accepted commands hold
  a key (a rejected request can be retried with the same key). `ClientCommandId` longer than 64 characters →
  `common.validation.failed` (`/clientCommandId`).
- Step 4: MOD drops members the schema does not declare, so only declared parameters reach the command and its
  records (CMD-U-027: no definition declares personal data). The value a verification observes is recorded without what is personal in it (MOD §4.6),
  on every way to it: everybody who sees the command reads the record. Field
  paths are prefixed `/arguments`. JSON numbers are culture-invariant; MOD argument schemas carry no units.
- Step 7 also limits a given reason to 500 characters (`common.validation.failed`, `/reason` `common.value.too_long`),
  for requests and for `RejectAsync`, where a reason is required.
- Step 8 applies to interactive users (`CommandIssuer.User`). A script can give no proof: when the constraints ask for one it is refused with
  `commands.step_up.not_possible`; the site setting is met by the proof at its publish (SCR §6). For users a proof is checked by IDN (`ValidateStepUp`: bound to the
  session, unexpired) and used once: CMD remembers used proofs for a day (`identity.stepup.invalid` on reuse); the start of an automation by hand uses the same memory (`IStepUpProofs`, AUT §6).
- `Timeout` ≤ 0 → `common.validation.failed` (`/timeout`); `ExpiresAt` = max(now, `NotBefore`) + `DefaultExpiry`
  (+ `ApprovalWindow` with four-eyes); `Approval.RequestExpiresAt` = now + `ApprovalWindow`.
- Approve/reject (in this order): `commands.command.not_found`, `commands.approval.not_pending`,
  `commands.approval.self_forbidden` (approver = requester identity), `commands.approval.expired` (window passed),
  `common.forbidden` (`ICommandAuthorizer.CanApprove`), when approving also `commands.requester_right_lost` (§7.1). `command.approved` queues
  the command.
- Groups (T2.01 part of §10): targets deduplicated, more than 5,000 → `commands.group.too_large`; group risk and the
  once-for-the-group reason and step-up are decided before any child exists (failure → the request is refused,
  no record); children are then requested with `GroupId` (reason and step-up not asked again). The
  `commandGroup.*` records, the issuer's visible scope for selectors, batching and progress are T2.03.

After validation: `RequiresApproval` → state `AwaitingApproval` (record `command.awaitingApproval`)
else `Queued` (record `command.queued`).

## 6. Lifecycle records (event log)

All command records are appended to the **target device's partition** (`WP_LOG`), so they are
ordered with the device's observations. Kinds and bodies:

| Kind | Body (besides envelope `dev`, `corr.command`) |
|---|---|
| `command.requested` | full `Command` at request time (arguments included; personal data none) |
| `command.rejected` | `{ id, error: { code, args, fields? }, path?, issuer?, reason?, groupId? }` — a request refused by validation has no `command.requested` record, so its rejection names what was requested; the rejection of a recorded command (approval expired) carries `id` and `error` only |
| `command.awaitingApproval` | `{ id, requestExpiresAt }` |
| `command.approved` / `command.approvalRejected` | `{ id, by, reason? }` |
| `command.queued` | `{ id, priority }` |
| `command.dispatched` | `{ id, attempt, nodeId }` |
| `command.succeeded` | `{ id, durationMs }` |
| `command.failed` | `{ id, failure }` |
| `command.timedOut` | `{ id }` |
| `command.expired` / `command.cancelled` | `{ id, by?, issuer? }` |
| `command.verified` / `command.unverified` | `{ id, observed: WpValue?, afterMs }` |

HIS reads these records as JSON without the commands module (HIS §5). `command.requested` and the first state record are appended in the same batch. The
`CommandSubscriber` (Order 200) applies records to the in-memory `PendingCommandStore` of the
partition (state machine below); terminal commands leave the store after 60 s (kept in a 24 h
read cache for `Get`; history has the rest).

Every update of a command (request, cancel, approve, reject: §6.2; dispatch outcomes in T2.02) runs as posted work on
the target's partition (`IPartitionDispatcher`, PIP §7.3): it reads the pending store, emits the records, and the
worker appends them and hands them to the subscribers before it runs anything else of the partition. Updates of one
command are therefore serialised (two concurrent cancels: one succeeds, the other is `commands.cancel.too_late`), and
`RequestAsync`/`CancelAsync`/`ApproveAsync`/`RejectAsync` complete once their records are in the log and applied.
Approval expiry runs in `OnTick`: an `AwaitingApproval` command past `RequestExpiresAt` gets
`command.rejected { id, error: commands.approval.expired }`. When the log refuses that record for good, it is written again after a minute, and so on until the log takes it (#1013);
nobody can approve the command meanwhile.

```mermaid
stateDiagram-v2
    [*] --> Requested
    Requested --> Rejected
    Requested --> AwaitingApproval
    Requested --> Queued
    AwaitingApproval --> Queued: approved
    AwaitingApproval --> Rejected: rejected / approval expired
    Queued --> Dispatched
    Queued --> Expired
    Queued --> Cancelled
    Queued --> Rejected: a right lost while it waited (§7.1)
    AwaitingApproval --> Cancelled
    Dispatched --> Succeeded
    Dispatched --> Failed
    Dispatched --> TimedOut
    Queued --> Failed: fail fast when disconnected (§7)
    Dispatched --> Queued: recovery requeue, attempt 2 (§8)
    Succeeded --> Verified
    Succeeded --> Unverified
```

Invalid transitions (e.g. a late `succeeded` after `timedOut`), and records of commands the partition does not
know, are ignored with log 2420 and counted (`watchpoint.commands.transitions.ignored`) — the first terminal
outcome wins.

Snapshots: `PendingCommandStore` items persisted via `IStateStore` (consumer `commands`, kind
`command`) by the same snapshot cadence as STA (CMD registers with STA's snapshotter
infrastructure: `ISnapshotParticipant`), and recovered through the PIP recovery handshake.
T2.01 provides the participant's two operations (`PendingCommandSnapshot.Collect`/`Restore`, one item per command
with the full `Command` as JSON; restoring also restores the idempotency keys); STA's snapshotter (T1.12) wires it,
and the subscriber reports its recovery checkpoint from then on (until then no replay is requested).
On a running node that gains a partition, the stored commands replace the ones it held of it (STA §8.3),
unless they end before the records the log still has and the ones held here are further.

### 6.1 Audit (T2.01b)

`CommandAudit` writes `commands.requested`, `rejected`, `approved` and `cancelled` (AUD §4.1); what a command did afterwards stays in HIS.

| Action | Written for | Actor | Details besides `path` |
|---|---|---|---|
| `requested` | `command.requested`; a group once (`commandGroup.requested`) | the issuer | `risk`, `arguments`, `withheld`, `needsApproval`; group: `count`, `retryOf` |
| `rejected` (`Denied`) | a refused request | the issuer | `code` |
| | the approver says no | the approver | `code`, `risk`, `requestedBy`, `group` |
| | approval too late, a right lost while it waited (§7.1) | `System` | the same, `approvedBy` |
| `approved`, `cancelled` | each command, also of a group | who did it | `risk`, `requestedBy`, `approvedBy`, `group` |

- **Actor.** The person, script or automation as it is; for an alarm action the alarm rule (`AlarmAction`), with the alarm among the objects.
  `runsAs` is the identity whose rights it uses. The correlation id is the command, or the group for its own records.
- **Argument values.** MOD marks no parameter of a command as personal or secret. So a value is written only when its type cannot hold a name
  or a text: number, yes or no, choice, duration. Every other parameter that was given is named in `withheld`. The record of a refused
  request holds no arguments.
- **Once.** The node that runs the partition writes it when it applies the log record, and the audit record has the id of that log record: what
  a restart or a takeover replays after the last snapshot is written again and stored once (AUD §5). A following node (§8.1) writes nothing.
- **Groups.** One record with the devices, above 1,000 only their number. Refused children: one record for each code. Waiting children that end
  together (approval too late, a right lost) are gathered for 10 s, one record for each code and node. A group refused as a whole is one
  `rejected`. Approving or cancelling a child is a decision of its own.
- **Never in the way.** The partition only puts the record in a queue (10,000); one task writes it and tries again after 1 s to 30 s. Health
  shows what waits and what was lost (HLT §5).
- **Not covered.** A node that is killed can lose what it had not handed to the audit: gathered refusals (10 s), the group records of a request
  it was working on, and, if the last snapshot came just before, a few records. Without the database, a takeover keeps the commands in memory
  (STA §8.3) and replays nothing older. The event log and the history have the commands in every case. Not written at all: a request refused
  for its form (key too long or used for something else, no device).

### 6.2 Requests on any node (T9.02b)

Requests, cancels, approvals and refusals run as the operation `commands.operation` at the owner of the target's partition (PIP §8.3), whichever
node the person is signed in on.

- **The node of the person** makes all checks of §5 (rights, reason, step-up, connection), and looks at the rights of an approval (§7.1). It sends the finished
  command, or the refusal, and who did it.
- **The owner** checks the state only: client key, still queued, still waiting for the approval, not one's own request, approval window. The errors come in the
  order of §5: the state first, then the rights as the other node saw them.
- **The answer** comes when the records are in the log and this node shows them, at most 2 s after the owner did it.
- **No answer** (`pipeline.operation.not_confirmed`): a request is repeated with the same `ClientCommandId`, the others with the same `Idempotency-Key`
  (API §5.5). They are done once: the owner knows the key, also after a restart and a change of the owner (§8.2).
- **Accepted means recorded** (#997). A key counts when `command.requested` is in the log: until then nobody gets the command as the answer to it. When the log refused that
  record, the next request with the key is a new command; the refused one was never sent.
- **Client key.** Two nodes that take the same request at the same moment ask the same owner, which gives the key to the first. The same key with another
  content at the same moment, for a device in another partition, is not noticed when the nodes have not read each other's record yet.

## 7. Dispatch (T2.02)

- One `ConnectionDispatcher` per connection on the node running that connection (§7.2). It owns a `PriorityCommandQueue` (four FIFO lanes by priority) fed by
  `command.queued` / `command.approved` records (the subscriber posts the command id to the
  dispatcher of the target's connection) and on recovery from the pending store.
- Dispatch loop:
  1. Take the highest-priority command whose device is **not locked** (per-device lock:
     one in-flight command per device) and whose `NotBefore` has passed; skip (leave queued)
     commands of locked devices.
  2. If `ExpiresAt` passed → `command.expired`.
  3. Check connection status: not `Connected`/`Degraded` → keep queued until expiry, unless
     `Commands:FailFastWhenDisconnected` (default **true** for user commands): then
     `command.failed` with `ConnectionDown` immediately (operators must know now), key
     `errors.commands.connection.down` (arg `state`; while the connection's package is being upgraded, IRT §11,
     `errors.commands.connection.upgrading`, also in state `Configured` or `Starting`). The setting applies to commands of people (issuer `User` or
     `Federation`); automations, scripts and alarm actions always wait until expiry (or the connection comes back).
     A connection about to run (`Configured` before the `Connections` start-up phase, `Starting`) is not down: its
     commands wait, so commands requeued by the recovery (§8, which runs before the connections start) are dispatched
     once it is up.
  4. Check the rights again (§7.1). Append `command.dispatched` (awaited, durable), lock device, call
     `IConnectionCommandChannel.ExecuteAsync` with `Deadline = now + Timeout` and the
     command's priority.
  5. Map the result: `Succeeded` → `command.succeeded`; `Failed` → `command.failed` with the
     connector's category and message (key `packages.<packageId>.<key>`, vendor code kept); `NotSupported` →
     `command.failed(NotSupported)` key `errors.commands.not_supported`; deadline reached (also when the connector
     ignores its cancellation, or returns `Timeout`) → `command.timedOut`, a later connector result is dropped; the
     connector throwing → `command.failed(InternalError)` key `errors.commands.connector.failed` (log 2413).
     The connection does not have the device, or not yet (IRT §7.5) → `command.failed(InvalidState)` key `errors.commands.target.not_ready`: it was not sent.
     A command whose device (or server) was deleted while queued → `command.failed(InvalidState)` key
     `errors.commands.target.not_found`.
  6. Unlock device; continue.
- Concurrency: up to `Commands:MaxInFlightPerConnection` (default 8) commands in flight per
  connection (the connector's `RequestGate` also limits).
- Cancellation: `CancelAsync` on Queued/AwaitingApproval → `command.cancelled`; on Dispatched →
  refused (`commands.cancel.too_late`).

### 7.1 Rights of a command that waited (T9.02p)

A command can wait for hours: for its approval, for `NotBefore`, for its connection. `CommandRights` therefore looks at the rights
once more, when the command is approved and just before it is sent:

- the requester may still give this command on this device, otherwise `commands.requester_right_lost`;
- the approver, if there was one, may still approve it, otherwise `commands.approver_right_lost`.

Either ends the command with `command.rejected`; it is not sent. An approver who approves such a command gets the same error (409).
The refusal is audited as `commands.rejected` (§6.1).
The rights are those of now, asked for the time of the request and of the approval: a schedule that ended while the command waited
does not stop it, a right that was taken away does. Whoever was disabled or deleted meanwhile has no rights left. A command already
sent stays as it is.

While the node has not read the rights for 60 s (RGT §11.1, `ICommandAuthorizer.MayMissChanges`), a command that a person asked for
(also over a federation link) or approved stays in the queue, until the rights are read again (looked at every 2 s) or its own time is
over; then it expires. What the service does by itself (automations, scripts, alarm actions) goes on with the rights read last: an
outage of the database must not stop it.

### 7.2 A connection and its partitions on different nodes (T9.02b)

The queue is where the connection runs; the node that runs the partition of the device decides and writes. Every node reads every command (§8.1), so
the node with the connection queues the commands of all its devices. It asks the owner of the partition before each step, with the operation
`commands.dispatch` (PIP §8.3); on one node both are the same.

- **Before sending** it looks at the device and the rights (§7.1). The owner looks at the state, the expiry and that no other node has a newer lease of the
  connection, and writes `command.dispatched` with the token of that lease. Only then is the command sent, with the same token.
- **No answer.** Nothing is sent. The same question is asked again after 1 s with the same id: when the first one was written, also by an owner that is gone,
  the answer is yes and the command is sent once, within 30 s of the first question, before its expiry and with the right (§7.1); else it ends as timed out or failed.
- **A partition without an owner** holds up only its own commands. In a cluster, after 500 ms it holds no place among the commands in flight, and it is asked with one command
  at a time until it answers. The order of the commands of a device stays.
- **The outcome** goes to the owner in the same way, repeated for up to 10 min; the next commands do not wait for that. An outcome of an attempt that was
  given up counts as late (metric, log 2420) and changes nothing.
- **Carried out, but the result is not in the log yet.** The request was answered before the command was sent, so nobody is told "failed" because of it: the command
  stays "sent" and gets its result when the log takes it, or ends as `errors.commands.outcome_unknown`. It is not sent again.
- **The log refuses the result for good** (#1013). The command is not left as "sent": the next tick of the partition ends it as `errors.commands.outcome_unknown`, on one node too. One
  that was not sent and whose end was refused expires at its time. When that record is refused as well, it is tried again every minute. A log that only does not answer is waited for.
- **The connection moves:** the queue is emptied, and the node that gains it queues what is `Queued`. This also holds for a node that has never
  run a partition: it takes part from the first record or second it follows (T9.03, CMD-U-126).
  A command that was written down as sent and that the runtime then refused because the connection is moving, or that still waited at the request gate of the connector when it moved, was not sent: it goes back into the queue as the next attempt.
  One that the connector had when it stopped is `errors.commands.outcome_unknown`; a handover waits up to 5 s for it (CLU §10).
- **The node stops** (`Commands`, HST §5.3, #924): nothing is taken from the queue any more; what is `Queued` stays so. The commands that the connectors have end or are interrupted within 5 s (IRT §7.2), and their
  results are written down before the pipeline and the event log stop, 7 s after the beginning at the latest. One that was written down as sent and not given to the
  connector goes back into the queue, as when a connection moves.
- **Clocks.** The 30 s are counted on the clock of the node with the connection alone. The 60 s after which a command is given up (§8) start at the time in the record
  and are counted by the owner, so the clocks of two nodes meet only when the partition gets a new owner. CLU §5 allows 2 s between them. Were the new owner
  ahead of the old one by more than 30 s and the timeout of the command, it could be sent after it is shown as "outcome unknown": once, never twice.

## 8. Recovery and failover (T2.02)

- After recovery, commands found in `Queued` are requeued; in `AwaitingApproval` keep waiting
  (expiry still applies).
- Commands found in `Requested` get their first state record (`command.queued`, or `command.awaitingApproval` when they need an
  approval): the two records of a request are one batch, but the log takes them one by one, and a node can end between them.
- The subscriber does not feed the dispatchers while the partition replays (`PartitionContext.IsRecovering`);
  `OnRecoveryCompleted` runs these rules as posted work on the recovered pending store.
- Commands found in `Dispatched` without outcome (node crashed during the call): if the command
  definition is `Idempotent` and `Attempt == 1` → requeued with `Attempt = 2`
  (`command.queued` record with attempt); otherwise `command.failed` with category `Conflict` and
  key `errors.commands.outcome_unknown` ("The outcome is unknown after a restart; check the device
  state").
- **In a cluster** (T9.02b) the node that sent a command may still be there. The owner of the partition, new or not, leaves a command in `Dispatched`
  alone while its connection has the token it was sent with. With a newer token the rule above applies. Without an outcome 60 s after its timeout it is
  `errors.commands.outcome_unknown` and not sent again. The owner looks at this every second, and also ends queued commands that no node looks after: at
  their expiry when no node has the connection (10 s later when one has), and at once with `errors.commands.connection.down` when the connection is switched off
  and a person asked (§7 step 3).

### 8.1 The commands of other nodes (T9.02b)

Every node shows every command, whichever node runs its partition (PIP §7.5). `CommandSubscriber.OnFollowed` applies the records of §6 like a
recovery: the live topics `commands` and `approvals`, `Get` and the lists cover them, and a group counts its children wherever they run.

- **Showing only.** Nothing is dispatched, expired or verified, and no record is written. Metrics and transition logs come from the node that
  runs the partition, once.
- **Groups** are known to every node (§10, *Every node knows the groups*).
- **An accepted command is found** on the node that accepted it (#912). When the event log servers elect a leader, the owner goes on writing while other
  nodes read nothing for some seconds (measured: up to 5 s), longer than the answer waits (§6.2). Until this node has read the records, `Get`, the lists,
  cancel and approve use what the owner answered; the first record read takes its place. The answer to a repeated request brings the command with it.
  For the children of a group this is not done: their ids are shown only once they were read.
- **A partition comes to this node.** A command that is not in the stored commands stays readable until the replay is complete. What did not come back then
  ended elsewhere: with an end this node knows it stays readable for 24 h, else it goes, since its end is only in the history. The same for a command that
  was accepted here and never read.
- **A 404 is no proof that nothing was sent.** Another node than the one that accepted a command answers `commands.command.not_found` until it has read it.
  Whoever asks for the command again uses the same `clientCommandId`: within 24 h the owner of the partition gives the first command back and sends nothing.
  This also holds after a restart and after a change of the owner (§8.2).
- **Memory.** Finished commands leave the working set as on the owner (`OnFollowedTick`). That they were there is remembered for the time of
  the read cache, for the snapshot after a takeover that keeps the memory (STA §8.3).
- Requests, cancels and approvals go to the node that runs the partition (§6.2); sending is in §7.2.

### 8.2 The client keys after a restart or a takeover (#916)

The same identity, key and content within `Commands:IdempotencyWindow` never sends a second command. The keys are in memory, on every node. A node learns
them from the records it applies or follows, and those from before its start from the log:

- **One reading at the start.** `ClientKeyReader` reads the `command.requested` records of the window from `WP_LOG`, in the background, up to the proven end of
  the stream (PIP §5.4), and with them the keys of the groups (`WP_SYS`, §10). Nothing new is stored: the records hold the key, the hash of the content and the
  time, also those of earlier versions. The reading begins with the hosted services, before all startup tasks, and runs beside them; until the log answers it tries
  again every second. It reads 4 parts of the range at once. A part that fails goes on alone; the keys count as known when all parts are complete.
- **No gap after it.** `ClientKeyCoverage` compares what was read with where each partition goes on. A stored snapshot that is further than both the reading and
  the records this node applied skips records: they are read too, and until then the keys count as not known. A log that is replaced during the
  reading (PIP §5.6) is read again.
- **While the keys are not known**, a request with a key this node does not know waits up to 5 s, on the node of the person and at the owner, and is then
  refused with `pipeline.operation.not_yet` ("the system has just started"): nothing was recorded or sent. A key that is known is answered at once. Requests without a
  key, cancels, approvals and the children of a group do not wait.
- **The log does not answer.** The reading is tried again every second. After a minute, and then every minute, log 2450 says so. There is no health item of its own:
  only a log that cannot be read holds it up, and that is red already (`log.cluster`, HLT §5).
- **Who meets it.** A person reads that the system has just started, that nothing was changed, and to try again in a few seconds. An automation
  asks again every 500 ms with the same key until the time of the step is over; then the step fails with this code (AUT §7). That
  time is 30 s when the automation says nothing (`timeout`, 1 s to 1 h), longer than the longest start measured below; a step with less than about 15 s, for
  example one that opens a door, can fail right after a start with that many records. Alarm actions have no key and do not wait.
- **Limits.** The log is the only source: when it keeps less than the window (`Log:Retention`, `Log:MaxBytes`) or was lost, the keys before are not known. A record that
  cannot be read is left out (2446). When the log holds two commands with one key from before #916, either of them is the
  answer. The repeat of a command that ended before the start gets its id, but `Get` answers `commands.command.not_found`: it is only in the history. While nodes of an earlier version run, an owner of that version has the fault of before, and a node of that version that asks says
  `pipeline.operation.not_taken`.
- **Cost.** Measured with 10 million records in the window, 100,000 commands with a key among them, log servers restarted and their file cache empty, everything on one
  machine with 4 cores, 4 starts each: the keys were known after 5.5–6.3 s with one log server and after 5.4–11.1 s with three; the node had its partitions after about 3 s of
  that. With 200,000 records and one reader it was 0.1–0.3 s. After such a start a new key can therefore be refused for some seconds: that is a limit, not a fault. A whole
  node with the 100,000 keys held about 36 MB. The number of keys has no upper limit, so that none is forgotten silently.

## 9. Verification (T2.03)

- When `command.dispatched` is applied and the command has `Verification` (`expectedEffect`), the subscriber registers a watcher
  `(device, property, expected)`. That record is applied before the connector is called, so no effect of the command is missed.
  A new attempt starts a new watcher.
- On each `property` record of that device/property whose value matches (`equals` / `in`): before the result the watcher only
  notes the value; after `command.succeeded` → append `command.verified` (via `PartitionContext.Emit`), remove watcher.
- `command.succeeded` sets the deadline = succeededAt + `within`. On `OnTick` past deadline → `command.unverified`. Any other
  outcome removes the watcher.
- At success time the command is verified at once when the current state matches or a matching value was noted since the dispatch:
  a door that opened and closed again before a slow system answered did open (the effect is often
  visible before the result arrives: always so for a connector in an isolated host, whose reports made during the call
  reach the node before its reply, IHO §5.2; verification therefore needs STA in the node).
- Verification failures can raise alarms through ALM rules on `command.unverified` records.
- Details (T2.03): an expected effect without `within` uses 10 s. The value is compared whatever its quality. The current
  value comes from STA's live store (`IStateReader`; STA applies a batch before the commands subscriber, order 100 < 200).
  Bodies: `observed` = the matching value (verified) or the current value (unverified), `afterMs` = time since success (0 when the effect came before the result).
  While a partition replays nothing is emitted (watchers are registered, from records and from the restored snapshot, and note
  matching values; a value noted before the snapshot is not in it);
  `OnRecoveryCompleted` checks every watcher of a succeeded command against the current state and the noted value, then the deadline tick applies as usual.

## 10. Group commands (T2.03)

- A request with `Devices` or `Selector` creates a **group**: `GroupId` = new command id; the
  selector is resolved once (REG query with the issuer's visible scope) → device ids (≤ 5,000,
  else `commands.group.too_large`).
- Group effective risk = one level above the highest child risk (normal → sensitive, sensitive →
  critical, critical stays critical). Reason, step-up and approval are evaluated **once** for the
  group.
- Group record `commandGroup.requested { groupId, path, args, issuer, count, targets[] }` in
  `WP_SYS`; then one child command per device (children carry `GroupId`), validated individually
  (a child failing validation is `Rejected` with its reason; others continue). The children of a partition go to its owner together, at most 100 and about
  512 KB in one operation (§6.2), the partitions side by side. The request is answered after at most one operation per partition without an owner (5 s); its
  children follow, with the same ids, as soon as it has one. One whose time (`ExpiresAt`) is over by then expires and is not sent.
  A node killed while children still wait for an owner asks for them no more; another one ends them when their time is over (*Missing children* below).
- `AllOrNone` (scripts): every device is validated before anything is recorded, and the first that fails refuses the request (args of its error and `deviceId`).
  What fails later, because a right went away meanwhile, still ends single children. `GetGroup` names the code of a child's refusal (`refusal`), on every
  node: the group records carry it with the end of the child.
- Batch dispatch: when the command definition is `Batchable` and the connection supports batch,
  the dispatcher groups queued children of the same group and connection into batches of up to
  `Commands:BatchSize` (100) and calls `ExecuteBatchAsync`; results mapped per child. Commands of the capability `ptz` go one by one through the lock of
  their camera (VID §7, IRT §7.8).
- `GroupCommandCoordinator` maintains counters per group (`total, succeeded, failed, timedOut,
  verified, unverified, rejected, pending`) and publishes `commandGroup.progress` (WP_SYS) at most
  every 500 ms and `commandGroup.completed` when all children are terminal.
- "Retry failed": `POST /command-groups/{id}/retry` creates a new group with the failed children.
- Details (T2.03):
  - The visible scope comes from `ICommandAuthorizer.VisibleDevices(issuer)`: `null` = every device (M2 fallback; RGT
    narrows it), otherwise the selector's `DeviceQuery.Within` is intersected with it.
  - `commandGroup.requested` carries `args` as requested (JSON; each child validates them), the resolved `targets`, and
    `retryOf` for a retry. All three group kinds are in `WP_SYS` with `p = 0` and `corr.command` = the group id.
  - Counters: `succeeded` counts every child that succeeded, verified or not (`verified` and `unverified` are parts of it);
    `failed` also counts expired and cancelled children; `pending` = children not terminal (a succeeded child still waiting
    for its effect is pending). A progress record is published only when the counters change; at most one every 500 ms per
    group, by the times of the records in the log, also when the log is slow (the latest counters are flushed at the end of the interval; only the
    records that share the names of more than 2,000 children come together); `commandGroup.completed` once, then log 2430.
  - A batch takes one in-flight slot of the connection and locks every device in it; children of the same group, command
    and connection that are ready are taken in queue order. A child left alone is dispatched with `ExecuteAsync` (no batch of
    one). The batch deadline is the earliest of its children's; a call that throws, or returns the wrong number of
    results, fails every child with `errors.commands.connector.failed`.
  - `ICommandService.GetGroup(id)` (counters and one child per target) and `RetryFailedAsync(id, issuer, reason?, stepUp?)`:
    the retry takes the children that failed, timed out or expired, and is validated again as a new group (a fresh step-up
    proof when needed; the original reason by default); no such child → `commands.group.nothing_to_retry`.
  - **Client key** (T2.03b, #450): `commandGroup.requested` also carries `clientKey` (the `ClientCommandId`) and `content`, a hash of
    the target as given (a selector, not the devices it selects), command, arguments, reason, priority, not-before and timeout; never
    the step-up proof. `WP_SYS` decides for the whole cluster, so the same request gives the same group after a restart and on another node:
    - Before a request with a key counts as new, the node reads the `commandGroup.requested` records (PIP §5.4 follower) up to the end the
      stream has at that moment. If the log does not answer, the request fails with `pipeline.log.unavailable`: never a second group.
    - Same identity, key and content within `Commands:IdempotencyWindow` → the existing group (id, number of targets), nothing is
      written. Another content, or a key that a single command holds → `commands.group.key_reused`.
    - The node that took the request repeats its answer. Any other node, and this one after a restart, checks rights, reason and step-up again
      (a fresh proof when needed); it refuses when the issuer may command none of the targets any more.
    - Two nodes at the same moment: both write, then read up to the end; the first record counts, the other node requests no child
      and returns that group.
    - Once a group is recorded its children are requested even when the client goes away. When the log stops answering right after the
      record, the repeat on this node goes on with the group. When the node dies before the last child is requested, the missing
      children are **not** requested by a repeat: it returns the group (*Missing children* below).
    - A request without a key reads nothing and is always new.
  - **Every node knows the groups** (T9.02v, #450). `GroupFollower` reads the group records of `WP_SYS` of the last 50 h at the start (a day until the
    commands may start, a day after the end, and a margin), and in a cluster goes on reading what the other nodes write. The children come from the
    commands of all partitions (§8.1). The two come in any order.
    - The records name the children that ended (`ended`: position of the target, command, state, time; at most 2,000 in one record, each child in one):
      a command leaves the pending store a minute after its end, and a node that starts later finds it here.
    - **One node writes** the progress and the end: the owner of partition 0, once it has read the log to its end. The next owner first writes what the
      one before left out. `commandGroup.completed` has the same id on every node, so it is in the log once.
    - A record the log does not take is written 5 s later with its children (log 2441). One that cannot be read is left out (2446).
    - `commandGroup.requested` also carries `reason`, `priority` and `timeout`, so the failed children can be retried from any node.
    - A group that ended before its records named the children stays unknown after a restart, as before.
    - Groups are kept in memory until 24 h after completion.
  - **Missing children** (T9.02v). A node can stop between the record of a group and the request of its last child. Nobody can tell a node that is gone from
    a slow one, so nobody else sends in its place; the time decides:
    - `commandGroup.requested` carries `expiresAt`, when the time of its children is over (§5: `DefaultExpiry` after the request or `notBefore`, and
      `ApprovalWindow` when one needs an approval). A command whose time is over is never sent, whoever asks for it.
    - Until then such a child has no `commandId` and the state `requested`; the UI says "Not confirmed yet", never that it runs or is done.
    - 10 s later (or `Cluster:MaxClockSkew` when that is more: by then its time is over on the clock of the node that sends too) the node that writes the groups has the missing children recorded, with the request of the
      group and its time (`MissingChildren`, every 30 s; log 2447). They expire like any other command, the group ends, and "retry failed" takes them.
    - A device gets one command of a group: the owner of its partition records no second one, also when the first node still asks for it.
    - A record without `expiresAt` (older) counts as over after the longest time there can be.
    - Known limit: when the whole site stops before a group record names a child that ended, and more than a minute after that end, nobody knows the child any
      more and it is recorded as missing although it was sent. Nothing is sent twice by itself, but "retry failed" would take it.

## 11. API and live (T2.04)

| Method and path | Permission | Description |
|---|---|---|
| `POST /api/v1/commands` | per command (authorizer) | Body `{ target: { deviceId } \| { deviceIds: [] } \| { selector: {…} }, command: "openable.open", arguments: {…}, reason?, stepUpToken?, clientCommandId, priority?, notBefore?, timeout? }` → `202 { id, isGroup, state, targetCount }` or 4xx with the rejection error (a `Rejected` command still gets an id in the response body for traceability) |
| `GET /api/v1/commands/{id}` | issuer, approvers, `commands.viewAll` | Command with full lifecycle; a 404 is no proof that nothing was sent (§8.1) |
| `GET /api/v1/commands?mine=true&device=&state=&from=&to=&group=&limit=&cursor=` | own; others need `commands.viewAll` | Recent (24 h cache) — older from `GET /api/v1/history/commands` (HIS §7.1), same readers |
| `POST /api/v1/commands/{id}/cancel` | issuer or `commands.cancelAny` | |
| `POST /api/v1/commands/{id}/approve` | `commands.approve` + scope, approver ≠ requester | |
| `POST /api/v1/commands/{id}/reject` | same | `{ reason }` |
| `GET /api/v1/devices/{id}/commands` | authenticated | `AvailableCommand[]` for the caller |
| `GET /api/v1/command-groups/{id}`, `POST /api/v1/command-groups/{id}/retry` | issuer; reading also `commands.viewAll` | Group with counters and children summary |

As built (T2.04), all endpoints require authentication; the rest is decided per request:

- **Request.** `202 { id, isGroup, state, targetCount }`. `target` holds exactly one of `deviceId`, `deviceIds`,
  `selector`; the selector takes the filters of `GET /api/v1/devices` (REG §11, as a JSON object; arrays for list
  filters) and is limited to the caller's `operate.devices.view` scope. Absent `arguments` are `{}`. The issuer is the
  token's user, session and client kind. A request refused by validation answers the rejection error with the
  rejected command's id in `args.commandId` (the `command.rejected` record carries the same id).
- **Read.** `GET /commands/{id}`: the issuer, a holder of `commands.viewAll` on the device, or a user the authorizer lets
  approve it (`CanApprove`); anyone else gets `commands.command.not_found`. `GET /commands` lists the commands readable
  now (`ICommandService.List`, newest first, cursor `(requestedAt, id)`): the caller's own, to any device, and with
  `commands.viewAll` also those of other users within its device scope; `mine=true` lists only the caller's own. `state`
  repeats or is comma-separated (camelCase names).
- **Names** (T2.16c). A command and a group carry `issuerUserName`, an approval `approvedByName` (live items: `IssuerUserName`,
  `ApprovedByName`): display names as they are now, `null` for an unknown or deleted user. Whoever may read the command may read them.
- **Cancel** by the issuer, or with `commands.cancelAny` on the device, else `common.forbidden`; `204`. **Approve /
  reject** `204`; the service checks `commands.approve` (`CanApprove`) and approver ≠ requester; `reject` needs a reason.
- **Groups.** `GET /command-groups/{id}` for the issuer or a holder of `commands.viewAll`; `retry` for the issuer only
  (a fresh step-up proof when the group needs one — proofs are single-use); `202` with the new group. Others get
  `commands.command.not_found`.
- **What a group counts** (T2.03d). The issuer reads the whole group. Anyone else reads the part on the devices
  `commands.viewAll` covers, as for the children in the command list: `children`, every counter (`total` is the number of
  these targets) and `completedAt` (set when all of these children are terminal, to when the last one became so; on every
  device covered, the group's own). A group without any covered device answers `commands.command.not_found` and is not on
  the topic. The topic sends a group again only when this part changed, and a change of rights resyncs it.
- **Available commands** (`GET /devices/{id}/commands`): `[{ command, parameters, effectiveRisk, requiresReason,
  requiresStepUp, requiresApproval, batchable, byArgument }]`, empty for an unknown device or a caller who may run nothing.
  `byArgument` (T1.25i) is `[{ argument, value, effectiveRisk, requiresReason, requiresStepUp, requiresApproval }]`: what
  each value of `riskByArgument` that raises the risk would require (§5 step 5). The request is checked again when sent.

Live topics (per-node sequence, no resume: a reconnecting client gets a new snapshot):

| Topic | Filter | Items |
|---|---|---|
| `commands` | exactly one of `{ "mine": true }` \| `{ "deviceIds": [...] }` (≤ 500) \| `{ "all": true }` (permission `commands.viewAll`, else `common.forbidden`) | `CommandLiveItem` on every transition, request included (not coalesced). Snapshot: the newest 1,000 matching commands readable now. A subscriber sees its own commands and, with `commands.viewAll`, others' within its scope |
| `approvals` | `{}` | `CommandLiveItem` of the commands awaiting approval the user may approve (not their own); once more when one leaves `awaitingApproval`, so the client drops it |
| `commandGroups` | `{ "ids": [...] }` (≤ 500) | `CommandGroupLiveItem` (counters, no children) on each progress or completion record (at most every 500 ms per group), coalesced by group; the issuer's groups, and with `commands.viewAll` the others' counted over the covered devices (*What a group counts*) |

`CommandLiveItem` carries the fields of the command DTO with enumerations as camelCase text and the issuer, arguments
and failure as JSON text (`issuerJson`, `argumentsJson`, `failureJson`), because live items are MessagePack.

A recovery (stored snapshot, replay) publishes every command it sets like a live transition, so a list that is open
meanwhile follows it and needs no fresh snapshot afterwards (T1.25g).

## 12. Settings

| Key | Default |
|---|---|
| `Commands:DefaultExpiry` | `PT5M` |
| `Commands:ApprovalWindow` | `PT5M` |
| `Commands:FailFastWhenDisconnected` | true |
| `Commands:MaxInFlightPerConnection` | 8 |
| `Commands:BatchSize` | 100 |
| `Commands:StepUpForCritical` | true |
| `Commands:IdempotencyWindow` | `P1D` |

## 13. Errors

`commands.target.not_found` / `disabled` / `orphaned` / `not_ready` (only as the message of a failure), `commands.not_supported`,
`commands.outside_schedule`, `commands.client_kind_not_allowed`, `commands.reason.required`, `commands.step_up.not_possible`,
`commands.connection.missing`, `commands.not_before.too_far`, `commands.group.too_large`,
`commands.cancel.too_late`, `commands.approval.self_forbidden`, `commands.approval.expired`,
`commands.requester_right_lost`, `commands.approver_right_lost`,
`commands.approval.not_pending`, `commands.outcome_unknown`, `commands.connection.down`, `commands.connection.upgrading`, `commands.connector.failed`,
`commands.group.nothing_to_retry`, `commands.group.key_reused` (409), `commands.key_reused` (409),
`commands.command.not_found` (no active command and
none finished in the last 24 h, as far as this node knows: §5, §8.1), plus connector failure messages. Failure message key (not an error):
`errors.commands.approval.rejected` (arg `reason`). Codes of other modules returned as they are:
`common.forbidden`, `common.validation.failed`, `model.command.not_found`, `model.type.not_found`,
`model.document.invalid` (with `model.value.*` field errors), `identity.stepup.required`, `identity.stepup.invalid`.

## 14. Observability

| EventId | Level | Message |
|---|---|---|
| 2401 | Information | Command {CommandId} {Path} on {DeviceId} by {Issuer}: {State} |
| 2410 | Warning | Command {CommandId} failed: {Category} {MessageKey} {VendorCode} |
| 2411 | Warning | Command {CommandId} timed out after {TimeoutMs} ms |
| 2412 | Warning | Command {CommandId} not verified |
| 2413 | Warning | Command {CommandId}: the connector threw instead of returning a result |
| 2420 | Debug | Ignored late transition {Kind} for command {CommandId} in state {State} |
| 2430 | Information | Group {GroupId} completed: {Counters} |
| 2440 | Error | Command dispatch of connection {ConnectionId} failed |
| 2441 | Warning | Group {GroupId}: a group record could not be appended |
| 2442 | Debug | Command {CommandId} waits for an owner of partition {Partition} (cluster, §7.2) |
| 2443 | Warning | A record about a command could not be written to the audit; it is tried again unless it could not be made (§6.1) |
| 2444 | Error | The queue for the audit is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start (the first and every 1,000th) |
| 2445 | Warning | The group records could not be read; they are read again in 5 s |
| 2446 | Warning | The record {Kind} with number {Sequence} cannot be read; it is left out |
| 2447 | Warning | Group {GroupId}: {Count} commands were never requested, the node that took the request was gone; their time is over, they are recorded and not sent |
| 2448 | Warning | The commands missing in a group could not be recorded; tried again in 30 s |
| 2449 | Information | The client keys of {Count} commands were read from the event log, {ElapsedMs} ms after it was needed (§8.2) |
| 2450 | Warning | The client keys of earlier commands could not be read from the event log for {Seconds} s: requests with a key this node does not know are refused; it goes on trying (§8.2) |

Metrics: `watchpoint.commands.requests` (counter by `path`, `outcome`),
`watchpoint.commands.latency` (histogram ms requested→terminal, by `path` and terminal `state`),
`watchpoint.commands.queue` (gauge by `connection`, `priority`, T2.02), `watchpoint.commands.verification`
(counter by `result`), `watchpoint.commands.transitions.ignored` (counter by `kind`). Request outcomes:
`accepted`, `rejected`, `duplicate`.

## 15. Tests

Unit: `tests/service/Watchpoint.Commands.Tests` (fake connection channel, fake log, TestClock).
Integration: `Watchpoint.IntegrationTests/Commands` (simulator connection).

| Id | Layer | Test |
|---|---|---|
| CMD-U-001 | U | Valid request → Requested + Queued records in the device partition |
| CMD-U-002 | U | Idempotent duplicate returns existing command, no new records |
| CMD-U-003 | U | Unknown/disabled/orphaned device rejected with codes |
| CMD-U-004 | U | Command not in type → `model.command.not_found`; unsupported optional capability → `commands.not_supported` |
| CMD-U-005 | U | Argument validation errors returned as field errors; defaults applied |
| CMD-U-006 | U | Effective risk from riskByArgument |
| CMD-U-007 | U | Authorizer denial → Rejected with `common.forbidden` and record written |
| CMD-U-008 | U | Outside schedule / client kind constraints |
| CMD-U-009 | U | Reason required for Critical |
| CMD-U-010 | U | Step-up required and validated (bound to session, single use) |
| CMD-U-011 | U | Fallback authorizer behaviour before RGT |
| CMD-U-012 | U | Approval required → AwaitingApproval |
| CMD-U-013 | U | Self-approval forbidden |
| CMD-U-014 | U | Approve → Queued; reject → Rejected with reason |
| CMD-U-015 | U | Approval expiry → Rejected (`commands.approval.expired`) |
| CMD-U-016 | U | Priority defaults per issuer kind and risk |
| CMD-U-017 | U | Raising to Critical requires permission or life-safety automation |
| CMD-U-018 | U | NotBefore too far rejected |
| CMD-U-019 | U | Expiry default 5 min (+ approval window) |
| CMD-U-020 | U | State machine: every allowed transition |
| CMD-U-021 | U | Late transitions ignored and counted |
| CMD-U-022 | U | Terminal commands leave the pending store after 60 s; `Get` still works from cache |
| CMD-U-023 | U | Command records serialise with envelope correlation |
| CMD-U-024 | U | Group request rejected outright when the group validation fails (reason/step-up) |
| CMD-U-025 | U | Cancel queued/awaiting → Cancelled; dispatched → too late |
| CMD-U-026 | U | Available commands for user reflect authorizer constraints |
| CMD-U-027 | U | Arguments never contain personal data (definitions check) |
| CMD-U-028 | U | Reason length limit |
| CMD-U-029 | U | Correlation (alarm/automation) propagated to records |
| CMD-U-030 | U | Snapshot participant serialises pending store and restores it |
| CMD-U-031 | U | Dispatcher takes highest priority first |
| CMD-U-032 | U | Per-device serialisation: second command on same device waits; other devices proceed |
| CMD-U-033 | U | Max in-flight per connection |
| CMD-U-034 | U | Fail fast when disconnected (default) |
| CMD-U-035 | U | Keep queued when fail-fast disabled; expires later |
| CMD-U-036 | U | NotBefore respected |
| CMD-U-037 | U | Dispatched record durable before the connector call |
| CMD-U-038 | U | Result mapping: succeeded / failed with category and message / not supported |
| CMD-U-039 | U | Deadline → TimedOut; late connector success ignored |
| CMD-U-040 | U | Connector exception → Failed(InternalError) |
| CMD-U-041 | U | Recovery requeues Queued commands in priority order |
| CMD-U-042 | U | Recovery: Dispatched + idempotent + attempt 1 → requeued attempt 2 |
| CMD-U-043 | U | Recovery: Dispatched non-idempotent → Failed outcome_unknown |
| CMD-U-044 | U | Recovery keeps AwaitingApproval with expiry |
| CMD-U-045 | U | Queue lanes FIFO within a priority |
| CMD-U-046 | U | Locked device commands skipped without blocking the lane |
| CMD-U-047 | U | Dispatcher survives connection restart (queued commands wait) |
| CMD-U-048 | U | Metrics recorded per outcome |
| CMD-U-049 | U | Commands for deleted device during queue → Failed target missing |
| CMD-U-050 | U | Fairness across priorities under load (Background still progresses when no higher work) |
| CMD-U-051 | U | Verification registered on success with expected effect |
| CMD-U-052 | U | Property record matching → Verified |
| CMD-U-053 | U | Already in expected state at success → Verified immediately |
| CMD-U-054 | U | Deadline via tick → Unverified |
| CMD-U-067 | U | Effect reported after the dispatch and gone before the result → Verified at success, `observed` = the effect, `afterMs` 0 |
| CMD-U-068 | U | Effect from before the dispatch, or of an earlier attempt, does not verify |
| CMD-U-069 | U | No verification deadline before the result; a command that fails is watched no longer |
| CMD-U-070 | U | Effect seen only during a replay → Verified when the recovery ends |
| CMD-U-071 | U | The snapshot of a gained partition (T9.02g) → replaces the commands and the sequence held here: one finished on the other node goes |
| CMD-U-072 | U | The position of the commands in memory (T9.02g) → the last record applied to the partition |
| CMD-U-055 | U | `in` expectation |
| CMD-U-056 | U | No expected effect → Succeeded terminal |
| CMD-U-057 | U | Group from ids and from selector (with visible scope) |
| CMD-U-058 | U | Group too large rejected |
| CMD-U-059 | U | Group risk one level higher |
| CMD-U-060 | U | Child validation failures don't block others |
| CMD-U-061 | U | Batch dispatch chunks per connection and maps results |
| CMD-U-062 | U | Non-batchable group dispatched individually under limits |
| CMD-U-063 | U | Group counters and progress throttled to 500 ms |
| CMD-U-064 | U | Group completed record |
| CMD-U-065 | U | Retry failed creates a new group of failed children |
| CMD-U-066 | U | Failure arguments stored as text: a list of strings is joined with ", " (not its type name) (T2.16) |
| CMD-I-001 | I | End-to-end open door on simulator → Succeeded → Verified records in the log |
| CMD-I-002 | I | Simulator refusal → Failed with package message key resolvable in en/fr/ar |
| CMD-I-003 | I | Simulator timeout mode → TimedOut at deadline |
| CMD-I-004 | I | Node crash during dispatch → recovery per §8 (with T2.02, written once T1.12's snapshot participant is merged: both the snapshot and the §8 requeue are needed) |
| CMD-I-005 | I | 1,000-door group (campus profile) → batched, all verified, progress events |
| CMD-I-006 | I | Disconnected connection → fail fast |
| CMD-I-007 | I | Pending commands snapshot persisted and restored (with T1.12: `PendingCommandSnapshot` is the `ISnapshotParticipant` of consumer `commands`; the subscriber reports the restored sequence as its recovery checkpoint) |
| CMD-I-008 | I | Priority under load: Critical command dispatched before 500 queued Background commands |
| CMD-I-009 | I | API POST /commands with Idempotency via clientCommandId |
| CMD-I-010 | I | API approval flow with two users |
| CMD-I-011 | I | Live `commands` topic delivers every transition in order |
| CMD-I-012 | I | `GET /devices/{id}/commands` for admin vs non-admin (fallback authorizer) |
| CMD-I-013 | I | Group API and retry |
| CMD-I-014 | I | Cancel via API |
| CMD-I-015 | I | Command records consumed by HIS into history (with T2.13) |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.01 | §4–§6 | CMD-U-001…CMD-U-030 |
| T2.02 | §7, §8 | CMD-U-031…CMD-U-050, CMD-I-001 (up to `Succeeded`), CMD-I-002, CMD-I-003, CMD-I-004, CMD-I-006, CMD-I-008 |
| T2.03 | §9, §10 | CMD-U-051…CMD-U-065, CMD-I-001 (`Verified`), CMD-I-005 |
| T4.05h | §9 (from the dispatch) | CMD-U-067…CMD-U-070 |
| T9.02g | §6 (snapshot of a gained partition) | CMD-U-071, CMD-U-072 |
| T2.04 | §11 | CMD-I-009…CMD-I-015 |
| T1.25g | §11 (recovery) | CMD-U-081 |

CMD-I-007 (pending store snapshot) is tested with T1.12, which wires `PendingCommandSnapshot` (§6).
