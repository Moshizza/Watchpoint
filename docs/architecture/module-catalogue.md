# Module and Class Catalogue

> Every module of Watchpoint on one page: what it is for, its main classes and its technologies. A name in
> `code` exists in the code. What is marked **planned** is not built yet; names there are suggestions. The
> detailed behaviour is in the linked documents.

## 1. How the code is organised

| Area | Form | Naming | Main technologies |
|---|---|---|---|
| **Service** (runs on each node) | .NET solution, one project per module | `Watchpoint.<Module>` (e.g. `Watchpoint.Alarms`) | .NET 10, C#, ASP.NET Core, EF Core, Npgsql |
| **Shared contracts** | A `Contracts` folder in each module; own assemblies where other processes or connectors need them | `Watchpoint.<Module>.Contracts`, `Watchpoint.Integration.Abstractions` | .NET 10 (no heavy dependencies) |
| **Helper processes** | Separate .NET executables started by the service | `Watchpoint.IntegrationHost`, `Watchpoint.ScriptHost` | .NET 10, gRPC, ClearScript (V8) |
| **Bundled third-party processes** | Supervised binaries | `nats-server`, `go2rtc` | NATS JetStream, go2rtc |
| **User interface** | TypeScript monorepo (pnpm workspaces) | `@watchpoint/<package>` | React 19, TypeScript, Vite |
| **Desktop shell** | Electron app wrapping the UI | `@watchpoint/desktop` | Electron, electron-builder |
| **Mobile app** (planned) | React Native app | `watchpoint-mobile` | React Native, Expo (builds in our own CI) |
| **Integration packages** | One .NET project per integration, packed as `.wpkg` | `Watchpoint.Integration.<Vendor>` | .NET 10, `Watchpoint.Integration.Abstractions` |
| **Company-side services** | Separate products operated by the company | Licensing portal (`src/portal`), push relay (`src/pushrelay`, in work) | ASP.NET Core, React, PostgreSQL |

```mermaid
flowchart TB
    subgraph Service["Watchpoint service (.NET)"]
        HOST["Host"] --> API["Api"]
        HOST --> CORE["Core modules<br/>Registry, Pipeline, State, Commands,<br/>Alarms, Automations, History..."]
        HOST --> PLAT["Platform modules<br/>Identity, Rights, Audit, Configuration,<br/>Licensing, Cluster, Secrets..."]
        CORE --> INT["Integrations runtime"]
    end
    INT --> IH["Integration host process"]
    CORE --> SH["Script host process"]
    IH --> PKG["Integration packages (.wpkg)"]
    API --> UI["@watchpoint UI packages"]
    UI --> DESK["Desktop (Electron)"]
    UI --> WEB["Web app"]
    UI -.shared models.-> MOB["Mobile (React Native)"]
```

## 2. Service — platform modules

| Module | Used for | Main classes / components | Technologies | Details |
|---|---|---|---|---|
| **Watchpoint.Host** | Starts the node as a Windows service, systemd unit or container; loads modules; supervises helper processes | `FirstNodeConversion`, one `…Module` class per module (`AlarmsModule`, `ApiModule`, …); in `Watchpoint.Hosting`: `ModuleLoader`, `Supervisor` (starts and restarts NATS, go2rtc and the hosts), `NodeSettings` | .NET Generic Host, `UseWindowsService`, `UseSystemd` | [Core runtime §1](../modules/core-runtime.md#1-the-service) |
| **Watchpoint.Api** | REST endpoints and live stream for all clients | Endpoints per module, `LiveHub` (SignalR hub), `LiveSubscription` (what each client watches, sequence numbers), `ProblemDetailsWriter` (errors as translation keys), `RateLimits` | ASP.NET Core minimal APIs, OpenAPI 3.1, SignalR + MessagePack | [API and live protocol](../modules/api-and-protocol.md) |
| **Watchpoint.Identity** | Sign-in, MFA, sessions, tokens, maintenance-mode gate | `SignInService`, `ILdapConnector`, `IOidcSignIn`, `MfaService` (TOTP, WebAuthn), `TokenService` (JWT and refresh rotation), `SessionRegistry`, `ILockoutManager`, the break-glass account | ASP.NET Core Identity, own LDAPv3 client, Fido2, Konscious Argon2 | [Users and rights](../modules/users-and-rights.md) |
| **Watchpoint.Rights** | Decide what each user may see and do; filter every list and live message | `User`, `UserGroup`, `RightGrant` (permission × scope × schedule × constraints), `PermissionCatalogue`, `ScopeResolver` (scopes → visible device sets), `RightsEvaluator`, `RightsCopyService` (copy/compare/re-apply/undo), `DriftService` | .NET, PostgreSQL | [Users and rights](../modules/users-and-rights.md) |
| **Watchpoint.Audit** | Immutable journal of all security-relevant actions | `AuditWriter`, `AuditRecord`, `HashChain` (tamper detection), `AuditQuery` | PostgreSQL / TimescaleDB | [Users and rights §7](../modules/users-and-rights.md#7-audit-trail) |
| **Watchpoint.Configuration** | Drafts, validation, atomic publish, versions, rollback, import/export | `Draft`, `ChangeSet`, `ConfigVersion`, `DraftValidator` (plain-language problems), `Publisher`, `DraftRollback`, `SoftLockService`, `ImportExportService` | EF Core, JSON Schema validation (JsonSchema.Net), ClosedXML (XLSX) | [Configuration management](../modules/configuration-management.md) |
| **Watchpoint.Storage** | All database access: store interfaces, database providers, store mapping, connection management, migration between databases | `IStateStore`, `IHistoryStore`, `IAuditStore`, `IStorageProvider`, `ProviderCapabilities`, `IStoreConnectionFactory`; provider in `Watchpoint.Storage.Postgres` (TimescaleDB). **Planned**: SQL Server provider, store mapping, migration between databases; other databases on demand | EF Core, Npgsql; planned: Microsoft.Data.SqlClient | [Data storage](../modules/data-storage.md) |
| **Watchpoint.Secrets** | Encrypted vault for passwords, keys and certificates | `SecretVault`, `IMasterKeyProvider` (DPAPI, key file, environment), `ISecretsAuditSink`, `SiteCertificateService` | .NET cryptography (AES-GCM), DPAPI | [Security](../operations/security.md#secrets-vault) |
| **Watchpoint.Licensing** | Footprint, licence verification, quotas, restricted mode, activation requests | `FootprintCollector`, `QuotaCheck` (device units, seats), `LicenceRequests` (online and offline), `PortalClient`; the signed format (Ed25519) is in `Watchpoint.Licensing.Format` | .NET cryptography (Ed25519 via NSec), WMI / `/sys` readers | [Licensing](../modules/licensing.md) |
| **Watchpoint.Cluster** | Node membership, leases with fencing tokens, work placement | `ClusterMembership`, `ILeaseManager`, `FencingToken`, `PlacementEngine` (connections and partitions to nodes), draining of a node | NATS JetStream KV | [Redundancy and multi-site](../modules/redundancy-and-multi-site.md) |
| **Watchpoint.Federation** (planned) | Links between sites, alarm handover, remote commands | `SiteLink` (mTLS gRPC), `LinkFilter`, `ResumeCursor`, `FederationIdentity`, `HandoverScheduler`, `RemoteQueryProxy` | gRPC, mTLS | [Redundancy §4](../modules/redundancy-and-multi-site.md#4-multi-site-federation) |
| **Watchpoint.Files** | Replicated file store (plans, symbols, snapshots, packages, client updates) | `FileStore`, `FileReplicator`, `FileCopyService`, `FileGarbageCollector` | Local folders, copied between the nodes | [System architecture §2](system-architecture.md#2-data-stores-and-what-lives-where) |
| **Watchpoint.Scheduling** | Calendars, holidays, time triggers for all modules | `Calendar`, `HolidaySet` (ICS import), `TimeTriggerService` | .NET, NodaTime (IANA time zones) | [Core runtime §4](../modules/core-runtime.md#4-scheduler-and-calendars) |
| **Watchpoint.Health** | System health dashboard and metrics | `HealthCollector`, one collector per subject (`DatabaseCollector`, `ClusterNodesCollector`, …), `CapacityAdvisor`, the diagnostic bundle (redacted) | OpenTelemetry, Prometheus exporter, Serilog | [Core runtime §6](../modules/core-runtime.md#6-system-health) |
| **Server-side texts** (in each module) | Server-side translation of reports, e-mails, notifications | Texts of a module are in its own embedded files; the texts of device types are in `types/i18n` | JSON | [Localisation](../modules/localisation.md) |

## 3. Service — supervision modules

| Module | Used for | Main classes / components | Technologies | Details |
|---|---|---|---|---|
| **Watchpoint.Model** (type catalogue) | Definitions of capabilities and device types; schema validation | `Capability`, `PropertyDefinition`, `CommandDefinition`, `EventDefinition`, `DeviceTypeDefinition`, `TypeCatalog` (standard library and packages), `TypeResolver`, `StateSummaryRules` | JSON Schema, .NET | [Servers and devices §5–6](../modules/servers-and-devices.md#5-device-types) |
| **Watchpoint.Registry** | Servers, devices, locations, tags, links | `Server`, `Device`, `DeviceLink`, `Location` (tree), `Tag`, `TagFamily`, `CustomFieldDefinition`, `InventoryReconciler` (rediscovery by native id, orphans), `RegistryReader` | EF Core, PostgreSQL (JSONB, materialised paths) | [Servers and devices](../modules/servers-and-devices.md) |
| **Watchpoint.Pipeline** | Ingest every observation in order per device, durably | `Observation`, `IngestService` (validation, units, no duplicates), `PartitionRouter`, `PartitionWorker`, `EventLogWriter`, `SideEffectQueue` | NATS JetStream, `System.Threading.Channels` | [Core runtime §2](../modules/core-runtime.md#2-event-pipeline) |
| **Watchpoint.State** | Current value of everything; fast queries; crash recovery | `PropertyValue` (value, quality, timestamps, origin), `StateStore`, `AggregateCounters` (per location/tag/server), `Snapshotter`, `StateRecovery` (snapshot + replay), `IStateChangeFeed` (since sequence S) | In-memory immutable collections, PostgreSQL snapshots | [Core runtime §3](../modules/core-runtime.md#3-live-state-store) |
| **Watchpoint.Commands** | Typed commands with lifecycle, priority, results and verification | `Command`, `CommandValidator` (schema, rights, schedule, state), `CommandApproval` (four-eyes), `ConnectionDispatcher` (priority), `CommandResult`, `Verifier`, `GroupCommand` | .NET, NATS JetStream (durable queue) | [Commands](../modules/commands.md) |
| **Watchpoint.Events** | Event model, event journal queries, operator notes | `Event`, `EventTypeLister`, `OperatorNotes`, `EventQuery` | TimescaleDB | [Events and alarms §1](../modules/events-and-alarms.md#1-events) |
| **Watchpoint.Alarms** | Alarm rules, lifecycle, procedures, escalation, audience, handover | `AlarmRule`, `RuleIndex` (fast matching), `OnSequence` (sequences in time), `Alarm`, `AlarmLifecycle`, `Procedure` / `ProcedureStep`, `EscalationStep`, `AlarmAudience`, `AlarmActionRunner` (snapshots, pop-ups, notifications); handover between sites is planned | .NET, CEL evaluator, TimescaleDB | [Events and alarms](../modules/events-and-alarms.md) |
| **Watchpoint.Expressions** | Safe CEL expressions for rules, synoptics and automations | `ExpressionCompiler` (parse and type-check against the model), `Evaluator` (cost-limited), diagnostics in plain language | CEL subset; one evaluator in C# and one in TypeScript, held together by the test vectors in `tests/expressions` | [Technology stack §2.6](technology-stack.md#26-why-cel-for-expressions) |
| **Watchpoint.Automations** | No-code flows: trigger → conditions → actions | `Automation` (flow document), `TriggerIndex`, `AutomationRun` (persisted step state), `ConcurrencyPolicy`, `DryRun`, tasks for operators | .NET, NATS JetStream (run state) | [Automations](../modules/automations.md) |
| **Watchpoint.Scripting** (in the service) | Manage scripts, identities, deployment to the script host | `ScriptDocument`, `ScriptDeployment`, `ScriptHostManager`, `ScriptHostLinkService` (gRPC). **Planned**: the script API with rights, triggers, script identities | gRPC | [Scripting](../modules/scripting.md) |
| **Watchpoint.ScriptHost** (process) | Run TypeScript scripts in sandboxes | `IsolatePool`, `ScriptIsolate` (memory/CPU limits), `ApiBindings`. **Planned**: test mode, debugging | V8 via Microsoft ClearScript, gRPC | [Scripting §1](../modules/scripting.md#1-language-and-runtime) |
| **Watchpoint.Notifications** | E-mail, SMS, push, webhooks with templates, quotas, retries | `NotificationRouter`, `Recipient`, `IOnCallResolver`, `Template` (per channel and language), `EmailChannelFactory`, `ISmsProvider`, `GsmModemChannel`, `WebhookChannel`, `FloodSummaries`; push is planned | MailKit, HTTP clients, serial port (System.IO.Ports) | [Notifications](../modules/notifications.md) |
| **Watchpoint.History** | Long-term storage and queries | `HistoryWriters` (batched COPY from the event log), retention, `AggregatesManager`, `HistoryQueries`, `HistoryArchiver` (Parquet), `PrivacyPurger` | TimescaleDB, Npgsql binary COPY, Parquet.Net | [History and reports](../modules/history-and-reports.md) |
| **Watchpoint.Reports** | Report templates, rendering, scheduling | `ReportTemplate`, `HtmlRenderer` (HTML → PDF), `CsvRenderer`, XLSX, `ReportSchedules` | PuppeteerSharp (headless Chromium), ClosedXML, Markdig | [History and reports §4](../modules/history-and-reports.md#4-reports) |
| **Watchpoint.Video** | Stream tickets, rights for video, gateway control, exports | `StreamTicket` (one-time), `GatewayClient` (go2rtc API), playback, PTZ priority, `ExportService` | go2rtc (WebRTC, MSE/HLS), HTTP API | [Video](../modules/video.md) |
| **Watchpoint.Synoptics** (service side) | Store and serve synoptic documents and their files | `DocumentValidator`, `DocumentMigrator`, `Bindings` (orphaned devices), `SmartSymbol`, `SiteSymbol` | JSON Schema, file store | [Synoptics](../modules/synoptics.md) |
| **Watchpoint.Maintenance** | System maintenance mode (suspend operation) and device maintenance | `IMaintenanceService` (scope, reason, auto-end), `MaintenanceAdmission` (with Identity), `ImpactCalculator` | .NET | [Desktop client §6](../clients/desktop-client.md#6-suspending-operation-maintenance-mode) |

## 4. Service — integration modules

| Module | Used for | Main classes / components | Technologies | Details |
|---|---|---|---|---|
| **Watchpoint.Integration.Abstractions** | The contract every connector implements (published, versioned) | `IConnector` (initialise, test, start/stop, describe), feature interfaces: `IDiscovery`, `IObservationSink`, `IStateRefresh`, `ICommandExecutor`, `IEventCatchUp`, `IVideoProvider`, `ITimeSync`, `ILookup`, `IDiagnostics`; `IConnectorContext` (services given to connectors) | .NET (minimal dependencies) | [Integrations §4](../modules/integrations.md#4-the-connector-contract) |
| **Watchpoint.Integration.Sdk** | Helpers so connectors stay small | `ObservationSink`, `DeviceMap`, `PollingLoop`, `ResiliencePresets`, `ConnectionStore` (cursors), `SecureHttp` (TLS pinning), `RedactionExtensions`, `ConnectorMetrics` | Polly | [Integrations §4.3](../modules/integrations.md#43-the-connector-context--what-watchpoint-gives-every-connector) |
| **Watchpoint.Integrations** (runtime) | Find, verify and run packages and connections | `PackageWatcher` (folder), `PackageVerifier` (signature, hashes), `PackageLoadContext` (one `AssemblyLoadContext` per package version, in `Watchpoint.Integrations.Loading`), `ConnectionManager`, `Connection` (state machine), `HostRegistry` (in-process, isolated, remote), `ConnectionUpgrade` (canary, rollback) | .NET `AssemblyLoadContext`, gRPC, file watcher | [Integrations](../modules/integrations.md) |
| **Watchpoint.IntegrationHost** (process) | Run connections outside the service (native SDKs, isolation, remote machines) | `HostLinkChannel` (gRPC), `HostPairing` (remote hosts), `ConnectionWrites`, `HostCertificates`; the limits for an isolated host (Job Objects, cgroups) are set by the service | .NET, gRPC over named pipes / Unix sockets / mTLS | [Integrations §6](../modules/integrations.md#6-integration-hosts-and-isolation) |
| **Watchpoint.Integration.Testing** | Shared quality checks for every connector | `ConnectorConformanceTests` (start/stop, resync, commands, back-pressure, redaction…), `IVendorSimulator` | xUnit | [Integrations §11](../modules/integrations.md#11-developing-a-connector-for-the-watchpoint-team) |

### 4.1 Integration packages

| Package | Used for | Main classes | Technologies |
|---|---|---|---|
| `Watchpoint.Integration.Simulator` | Demos, training, tests | `SimulatorConnector`, `ScenarioPlayer` | .NET |
| `Watchpoint.Integration.Ping` | Reachability of hosts and URLs | `PingConnector`, `HttpCheck` | .NET `Ping`, HttpClient |
| `Watchpoint.Integration.Cameras` | IP cameras without a VMS: ONVIF and RTSP (in work) | `CamerasConnector`, `CameraSession` | .NET, own client |
| `Watchpoint.Integration.Modbus` | Modbus TCP points | `ModbusConnector`, `MappingTemplate` | .NET, own client |
| `Watchpoint.Integration.Mqtt` | MQTT topics as points | `MqttConnector`, `MappingRule`, `TopicPattern` | MQTTnet (MIT) |
| `Watchpoint.Integration.Snmp` | SNMP polling and traps | `SnmpConnector`, `MibParser` | Lextm.SharpSnmpLib (MIT) |
| `Watchpoint.Integration.Bacnet` (planned) | BACnet/IP objects | `BacnetConnector`, `CovSubscriptionManager` | Open-source BACnet stack (to select) |
| `Watchpoint.Integration.OpcUa` (planned) | OPC UA servers | `OpcUaConnector`, `AddressSpaceBrowser` | **open62541** (C library, MPL-2.0) through a thin native wrapper, run in an isolated integration host |
| `Watchpoint.Integration.Salto` (planned) | Salto Space access control | `SaltoSpaceConnector`, `ShipClient`, `ShipMessageSerializer`, `DoorStatusPoller`, `AuditTrailReader`, `SaltoCommandMapper`, `SaltoErrorMapper` | .NET, XML serializer, TCP/HTTPS | [Salto Space](../integrations/salto-space.md) |
| `Watchpoint.Integration.Milestone` (planned) | Milestone XProtect video | `XProtectConnector`, `XProtectConfigurationReader`, `XProtectEventSubscriber`, `XProtectStreamProvider`, `XProtectPtzController`, `XProtectExportClient` | .NET, Milestone REST/API Gateway and/or MIP SDK (isolated, Windows) | [Milestone XProtect](../integrations/milestone-xprotect.md) |
| `Watchpoint.Integration.VanderbiltSpc` (planned) | Vanderbilt SPC intrusion | `SpcPanelConnector`, `SpcEventReceiver`, `SpcCommandClient`, `SpcStateMapper` | .NET, interface per vendor documentation | [Vanderbilt SPC](../integrations/vanderbilt-spc.md) |

## 5. User interface (TypeScript monorepo)

| Package | Used for | Main components | Technologies |
|---|---|---|---|
| `@watchpoint/api-client` | Typed access to REST and live stream | Generated types and typed REST client, `ApiClientProvider` | openapi-typescript (generation), openapi-fetch, TanStack Query |
| `@watchpoint/live` | Live stream | `LiveClientProvider` (subscriptions, resume, resync), `DeviceStateProvider` | @microsoft/signalr + MessagePack |
| `@watchpoint/model` | Shared TypeScript types and rules (also used by mobile) | Device/type/capability types, state-summary helpers, permission helpers | TypeScript |
| `@watchpoint/expressions` | CEL evaluator shared with the server sandbox | `parse`, `check`, `evaluate`, diagnostics | TypeScript (own interpreter) |
| `@watchpoint/i18n` | Translations, RTL, formats | Texts in en, fr and ar, direction, date/number/unit formatters, pseudo-locale | ICU messages (intl-messageformat), Intl API |
| `@watchpoint/ui` | Design system | Buttons, forms (generated from JSON Schema), dialogs, `DataGrid` (virtualised), trees, state badges and colours, icons, themes (dark control-room, light, high contrast) | shadcn/ui (Radix + Tailwind CSS), TanStack Table/Virtual, Lucide icons, react-hook-form |
| `@watchpoint/operation` | Operation side | `AlarmConsole`, `AlarmDetails`, `ProcedureRunner`, `EventJournal`, `ExplorerPage` (by location/server), `DevicePage` (generated from type), `CommandButton` (inline status), `CommandJournal`; synoptic viewer in `src/synoptics`; video in `src/video` (`VideoTile`, `VideoWall`, `Timeline`, `PtzControls`, `JoystickPanel`) | React, Zustand, Konva, WebRTC, Gamepad API |
| `@watchpoint/configuration` (**desktop build only**) | Configuration side | `PackagesCataloguePage`, `ConnectionWizardPage` (generated forms, test, discovery), `DeviceEditor`, `LocationEditor`, `AlarmRuleEditor`, `ProcedureEditor`, `AutomationEditor`, `GroupsPage`, `RightsEditor`, `RightsCopyWizard` (source → targets → options → preview → apply), `DraftBar` (validation + publish), `LicencePage`, `MaintenanceDialog`, `HealthPage`; synoptic editor in `src/synoptics`; the script editor and maps are planned | React Flow (automations), Monaco Editor (expressions), Konva, pdf.js |
| `@watchpoint/web` | Web client entry (operation only) | App shell, routing, sign-in | Vite build, no configuration package included |
| `@watchpoint/desktop-ui` | The UI that the node serves to the desktop client | App shell with operation and configuration | Vite build |
| `@watchpoint/desktop` | Desktop client (Electron) | Main process: `WindowManager` (several screens), `TokenVault` (OS keychain), `MdnsBrowser` (finds nodes), `TrustManager` (certificate pinning), `KioskGuard`; preload bridge; the updater is planned | Electron, electron-builder, bonjour-service, Electron safeStorage |

## 6. Mobile app (planned)

| Package | Used for | Main screens / components | Technologies |
|---|---|---|---|
| `watchpoint-mobile` | Alarms and events on iOS and Android | `SignInScreen` (QR enrolment, SSO, MFA), `AlarmListScreen`, `AlarmDetailsScreen` (procedure, comments, snapshots), `EventsScreen`, `NotificationSettingsScreen`, `ProfileScreen`, `PushRegistration`, `BiometricLock` | React Native, Expo, Expo Notifications, expo-secure-store, shared `@watchpoint/api-client`, `@watchpoint/model`, `@watchpoint/i18n` |

## 7. Tools

| Tool | Used for | Technologies |
|---|---|---|
| `wpctl` | `Watchpoint.Ctl`: lets a node join a cluster. **Planned**: status, logs, backup/restore, reset admin, maintenance mode, diagnostics, certificate renewal | .NET console app |
| Setup wizard (planned) | First-run configuration | Part of the UI (`@watchpoint/configuration`) + local-only setup endpoint |
| Package builder (`wppack`, planned) | Build, sign and validate `.wpkg` integration packages | .NET tool, Ed25519 signing via KMS/HSM |
| Installers (planned) | MSI, .deb/.rpm, OCI images, Helm chart, client installers | Inno Setup, nfpm, Docker/Podman, Helm, electron-builder (NSIS, MSIX) |
| `wpsim` | Simulated devices for tests and demos | .NET |
| `wptypes` | Checks the documents in `types/` and generates code from them | .NET |
| Load test kit (planned) | Device simulator and scenarios | `wpsim` and k6 |

## 8. Company-side services (outside the product)

| Service | Used for | Main components | Technologies |
|---|---|---|---|
| **Licensing portal** | Customer/partner accounts, orders, activation requests, review queue for the licensing team, signed licence issuance, renewals | `OrderService` (orders, CSV import), `ReviewEndpoints`, `IssueService` (signing key in a separate signer process, `Watchpoint.Portal.Signer`, or an HSM), `ReminderService`, `CheckInService` | ASP.NET Core, React, PostgreSQL, PKCS#11 |
| **Push relay** (in work) | Forward minimal alarm notifications to Apple/Google for mobile apps | `SiteRegistration`, `PushForwarder` (APNs, FCM), rate limiting | ASP.NET Core, APNs/FCM APIs |
| **Update repository** (planned) | Distribute signed releases, APT/YUM repositories, client updates for sites with internet | Static signed artefacts, repository metadata | Object storage + CDN |

## 9. Cross-cutting libraries used everywhere in the service

| Concern | Library |
|---|---|
| Logging with redaction | Serilog |
| Metrics and traces | OpenTelemetry .NET |
| Resilience | Polly |
| Validation of documents | JsonSchema.Net |
| Time zones | NodaTime |
| Testing | xUnit, Shouldly, Testcontainers (PostgreSQL, NATS), Playwright (UI), Vitest |
| Static analysis | .NET analyzers, Semgrep Community Edition, ESLint, TypeScript strict mode |

All licences must be re-checked by legal before the first commercial release (see
[Technology stack](technology-stack.md)).
