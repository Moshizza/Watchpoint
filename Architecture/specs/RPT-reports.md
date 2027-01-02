# RPT — Reports

| | |
|---|---|
| Spec id | RPT |
| Projects | `src/service/Watchpoint.Reports`, UI in `src/ui/packages/operation/src/reports/` (viewer, run, schedules) and `src/ui/packages/configuration/src/reports/` (template editor) |
| Milestone | M5 |
| Tasks | T5.06 (§4–§7), T5.07 (§8–§9) |
| Event id range | 3250–3299 (History/Reports range; HIS uses 3200–3249) |
| Design docs | [History and reports §4](../../docs/modules/history-and-reports.md#4-reports) |

## 1. Purpose and scope

- **Report templates** built from blocks (title, text, KPI, table, chart, page break) bound to
  **data sources** from a catalogue — no SQL for users.
- Rendering to **HTML** (on screen), **PDF** (headless Chromium), **XLSX** (ClosedXML) and **CSV**.
- Eight **standard templates**; site templates editable by configurators.
- **Scheduled reports** with relative time ranges, delivered by e-mail (NOT) and stored in FIL;
  optional export folder (§8.6).
- **BI views**: curated read-only SQL views and a read-only database role for external tools (§7.1).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HIS (`IHistoryQueries`, aggregates), ALM/CMD/EVT/AUD/MNT/REG (data providers), RGT (rights of the requesting identity), FIL (outputs), NOT (delivery), SCH (calendars for shift ranges, Cronos for cron), CFG (template and schedule object types), API (jobs), PuppeteerSharp (MIT) with an optional `chrome-headless-shell` (§6.3), ClosedXML (MIT), NodaTime (Apache-2.0) | UIO/UIF (viewer, editor), AUT (M8 "run report" action), operators and managers |

## 3. Layout

Log event ids: 3250–3299 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Reports/
├── Contracts/  ScheduleTrigger.cs, IScheduleTriggers.cs and IOpeningHours.cs (SCH, given by the host), ReportTemplate.cs (template, parameters, blocks), IReportDataSource.cs (source, descriptor, context, data set),
│               ReportErrors.cs, ReportPermissions.cs
├── Internal/
│   ├── Catalogue/DataSourceCatalogue.cs
│   ├── Model/ TemplateValidator.cs, ParameterValues.cs, ReportRange.cs (relative ranges), Placeholders.cs, ReportJson.cs
│   ├── Providers/ (one class per data source), LocationNames.cs
│   ├── Execution/ ReportExecutor.cs, ParameterResolver.cs, BindingKeys.cs
│   ├── Rendering/ HtmlRenderer.cs, ChartModel.cs, SvgChartRenderer.cs, MarkdownText.cs, ValueFormatter.cs, ReportTexts.cs, Html.cs, Paper.cs, report.css, Fonts/
│   ├── Pdf/ PdfBrowser.cs, PdfCheck.cs
│   ├── Schedules/ ScheduleService.cs, ScheduleStore.cs, ScheduleTimes.cs, ScheduleTriggers.cs (SCH), ScheduleCalendars.cs, ScheduleWorker.cs
│   ├── Standard/ (standard templates, JSON)
│   ├── Configuration/ReportTemplateObjectType.cs, Storage/ (ReportsDbContext.cs, TemplateStore.cs, Migrations/)
│   └── ReportService.cs
├── ReportsEndpoints.cs
└── ReportsModule.cs
```

## 4. Template model (T5.06)

```csharp
public sealed record ReportTemplate(string Key, LocalizedName Name, LocalizedName? Description, IReadOnlyList<ReportParameter> Parameters,
    IReadOnlyList<ReportBlock> Blocks, PageSetup Page);
public sealed record ReportParameter(string Name /* ^[a-z][a-zA-Z0-9]{0,31}$ */, ParameterKind Kind, LocalizedName Label, JsonElement? Default,
    bool Required, IReadOnlyList<string>? Options /* Enum */);
public enum ParameterKind { TimeRange, Scope /* locations */, Users, UserGroups, Priority, Text, Number, Boolean, Enum, Devices, Property /* arguments only */ }

public abstract record ReportBlock(string Id);      // JSON member "type": title | text | kpi | table | chart | group | pageBreak
public sealed record TitleBlock(string Id, LocalizedName Text, int Level /* 1–3 */);
public sealed record TextBlock(string Id, LocalizedName Markdown);
public sealed record KpiBlock(string Id, IReadOnlyList<KpiItem> Items);
public sealed record KpiItem(LocalizedName Label, DataBinding Data, string Column, Aggregate Aggregate /* Sum | Average | Min | Max | First */, bool Compare);
public sealed record TableBlock(string Id, DataBinding Data, IReadOnlyList<TableColumn>? Columns, LocalizedName? Title, int? MaxRows, IReadOnlyList<string>? Totals);
public sealed record ChartBlock(string Id, DataBinding Data, ChartKind Kind /* Bar | StackedBar | Line | Area | Pie | Heatmap */, string X,
    IReadOnlyList<string> Series, string? SplitBy /* its values become the series */, LocalizedName? Title);
public sealed record GroupBlock(string Id, DataBinding Data, string By, IReadOnlyList<ReportBlock> Blocks);   // repeated per value
public sealed record PageBreakBlock(string Id);
public sealed record DataBinding(string Source /* "alarms.stats" */, IReadOnlyDictionary<string, JsonElement> Arguments);
public sealed record PageSetup(PaperSize Size /* A4 | Letter */, PageOrientation Orientation, LocalizedName? Footer);
```

- An argument whose value is `"{{param.x}}"` is the value of that parameter, of the same kind. Texts may hold `{{param.x}}`,
  `{{site.name}}`, `{{range.from}}`, `{{range.to}}` and, within a group, `{{group}}`. What a value holds is not read again.
- Values: a time range is `{ "from", "to" }` or `{ "relative": "previousDays:7" }` (§8.1), at most 366 days; locations, users and groups are
  lists of ids (≤ 200), devices of 1 to 8 (`too_many`); a text has at most 200 characters. A property is a path (`climate.temperature`) and only
  an argument: which properties there are depends on the devices.
- Templates of the site are the CFG object type `reports.template` (`config.reports.view`, `config.reports.edit`, `config.publish`). The
  standard ones (`std.*`) ship with the product and are read-only: a copy is made to change one.
- Validation, at every check of a draft and again before a run: sources, arguments and columns exist, numbers where something is measured,
  parameters exist, ids are unique, the key is free and not `std.*`, groups at most 3 deep, at most 100 blocks. A problem is
  `reports.template.invalid` with the path, a stable reason and, for some, the `name` it is about. Unknown JSON members are refused.

## 5. Data sources (T5.06)

```csharp
public interface IReportDataSource
{
    DataSourceDescriptor Descriptor { get; }   // key, permissions, arguments, columns, aggregated, sensitive
    Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct);
}
public sealed record ReportContext(ICurrentUser Reader, string Culture, string TimeZone, DateTimeOffset Now, int RowLimit);
public sealed record DataSet(IReadOnlyList<DataColumn> Columns, IReadOnlyList<object?[]> Rows, bool Truncated, IReadOnlyList<DateTimeOffset>? Periods);
```

**A report shows nothing its reader could not see in the application.** A source gets the **person**, not a scope, and asks the module that
owns the data for that person (`IAlarmHistoryReader`, `IEventReader`…): the endpoints of the module use the same code, so the rule is written
once. Rights are read at the run: who lost one since the request gets the report of the rights of now, or `reports.datasource.forbidden`.

Catalogue v1 (sources live in RPT and call the module that owns the data; all permissions are needed unless it says "or"):

| Key | Rows | Permission |
|---|---|---|
| `alarms.stats` | per period, rule, band, location, source: raised, acknowledged, closed, false; time to acknowledge (mean, 90%, longest) and to close (mean, 90%) | `alarms.view` |
| `alarms.list` | alarms with times, people, report, outcome | `alarms.view` |
| `operators.performance` | per person: alarms acknowledged, closed, times to acknowledge and close. **Sensitive** | `alarms.view` and `reports.operators` (given to nobody by default) |
| `events.counts` / `events.list` | numbers per period, kind, category, severity, location / events | `operate.events.view` |
| `notes.list` | notes of the operators | `operate.events.view` |
| `access.summary` | per door, or per period: granted, refused, share refused, duress | `operate.events.view` |
| `access.denials` | refused passages with the reason; the holder is masked without `operate.personalData.view` | `operate.events.view` |
| `devices.availability` | per device or server: outages, time offline, longest, availability, faults | `operate.events.view` |
| `intrusion.list` | arming and disarming | `operate.events.view` |
| `intrusion.arming` | per area and end of an open period of a calendar: on time, late, not armed | `operate.events.view` |
| `commands.list` / `commands.stats` | commands / numbers per command, device, user, state | none: the own ones; with `commands.viewAll` those of others |
| `audit.list` | audit trail. **Sensitive** | `admin.audit.view` |
| `maintenance.periods` | maintenance periods | `config.maintenance` or `admin.audit.view` |
| `property.series` | per period and device: mean, smallest and largest value of one numeric property, with its unit | `operate.history.view` |

- A run with a **sensitive** source is written to the audit trail (`reports.run`: who, template, sources, range) before it is shown; without the
  record there is no report.
- `alarms.list` names who acknowledged and closed an alarm, `commands.list` who gave a command, and notes and arming their author, as the history does. A template that **groups,
  splits or charts by** such a column, or asks `commands.stats` for numbers per user (also by a parameter), is a
  report about named people: to edit or publish it (`reports.template.invalid`, `needs_operators`) and to run it needs
  `reports.operators`, and each run is audited.
- `devices.availability`: an outage is cut at the range. What was offline before is looked for 31 days back; coming back without having left
  counts from the start of the range. What had neither outage nor fault is not listed. While a server is away its devices have no
  events (EVT §5): the server is listed, not each device.
- `intrusion.arming`: armed within 30 minutes after the end is on time. Before its first known change an area was in the other state.
- `property.series`: 1 to 8 `devices`, one `property`, a `range` and a `period`. A device whose history the reader may not see is left out, and
  each block with this data says that some are missing, without a name or a number; a deleted one reads the same. **A period without a value is a
  gap, never 0.** The mean is that of the recorded values, not weighted by how long each lasted, and a block that shows it says so. It reads the numbers per hour (HIS §10), and
  the last 3 hours from the values themselves, because those numbers come later. The hour in which the range starts counts in whole; in a time zone with half hours an
  hour belongs to the period it starts in. The window of a restricted site applies (LIC §10).
- `operators.performance`, `commands.list` and `commands.stats` take `users` and `userGroups`: only the work of these people, both together. The
  members of a group are those of the time of the run; a group without members, or a deleted one, is nobody and not everybody. **To choose persons makes a report about
  named people**, as grouping by them does.
- The alarms of deleted rules are only for who sees everything (ALM §13). For the others a line of the report says that they are not included,
  without a number.
- `alarms.stats` and `events.counts` take `range`, `locations`, `period` (hour, day, week, month of the reader's time zone), `groupBy` and
  `thenBy`; they are computed by the database (HIS §7), at most 10,000 rows. Events: at most 32 days.
- Limits: lists 50,000 rows for XLSX and CSV, 5,000 for HTML, 2,000 for PDF, 200 in a preview; what was cut says so in the output. A source has
  60 s. **One** time limit covers the wait, the queries and the rendering: 60 s for a preview, 10 min for a run.
- A node makes two previews at a time and a person one (`reports.busy`).

## 6. Execution and rendering (T5.06)

### 6.1 Run

A **preview** answers at once (HTML, tables cut at 200 rows). A **run** makes files in a job:

1. The request is checked: template, rights, parameters. A relative range is the one of the request. The run is a row of `runs`.
2. It waits for its turn: one report at a time per node, at most 20 waiting (`reports.queue_full`), at most 3 of one person (`reports.busy`).
3. When it is made, the rights are those of that moment: who was disabled, or lost a right, has none (`reports.datasource.forbidden`).
4. The sources are read (a question asked twice is read once; 4 at a time), the formats are written to a temporary file, not to memory, and
   stored in FIL (category `report.output`, 200 MB, 90 days, sensitive). One limit of 10 min covers reading and rendering.
5. **A file is for the person the report was made for**, as long as that person holds `reports.run` and the permission of every source in it
   (and `reports.operators` for a report by person). Nobody else can open it, not even an administrator.
6. A run that the node could not end is `reports.interrupted` at its next start; one of a schedule waits again (§8.2). Runs are forgotten with their files.

### 6.2 HTML

- One self-contained document: no script, nothing loaded from elsewhere, and a content policy in the document that says so
  (`default-src 'none'`). Right to left for Arabic. The head names the site, the parameters, the time of the run and the time zone.
- **Text from users and devices is never markup**: `Html.Encode` is the only way into the document. Markdown text blocks (Markdig, BSD-2) have
  no HTML; a link or an image shows its text only; parameters are filled in after the Markdown was read.
- Numbers, times and durations have fixed forms per language, so that a report is the same on every server.
- **Charts** are inline SVG, the same drawing for the same data. Names are rows with bars from the reading side, times run in the reading
  direction, and a right-to-left report is mirrored. A period without data is shown empty. A series keeps its colour when another is
  missing. The priority bands have the colours of the site for light (REG §4, `DataColumn.Colours`), other series those of the palette. More than 8 series or 6 slices are folded into "Other", more than 30 names are left out and counted. Every mark has a title, and
  the numbers can be opened as a table.
- All tables together have at most 200,000 values, a group at most 100 repetitions.

### 6.3 PDF

The HTML document of §6.2 (2,000 rows per table, 12,000 values in all, which need about 600 MB) printed by a headless Chromium (`chrome-headless-shell`), with a page of its own (`Paper`):
size and margins of the template, site and title above, the template's footer (else the time and the zone) and "page / pages" below. A chart is
never higher than a page. Tables repeat their head.

- **PDF is optional.** The browser is not part of the service: `Reports:Pdf:Browser` names it, `<install>/chromium/` otherwise. Without it there
  is no PDF (`reports.pdf.unavailable`, reason `not_installed`), and `GET /report-formats` says why.
- **We ship no browser**; the administrator installs one. The builds that Google offers for automation (Chrome for Testing) come under Google's
  Terms of Service, not under a licence that lets us give them on, and a browser needs its security updates sooner than our releases come. The
  tests download the version pinned in `deploy/versions.env`.
- **The browser runs in its sandbox or not at all.** When it cannot start with it, there is no PDF (reason `sandbox`; `not_started` for
  anything else), and the health of the node says so (HLT §5). The node tries it after its start and every 10 min while it does not work,
  also when it worked before.
- **A browser per document**, with an empty profile that is deleted afterwards and none of the service's environment variables.
- The service talks to it over a pipe (`--remote-debugging-pipe`) that only the two processes hold, not over a port.
- The document is made in the empty page that the browser starts with. To open another one is only for a browser without a page: the browser library can
  miss the event that a new page is there, and then waits for it without an end.
- Scripts are off. Every request that is not `data:` is refused; names resolve to nothing and the proxy leads nowhere.
- It is ended after 120 s (`Reports:Pdf:Timeout`) or above 1 GB of its processes' own memory (`MemoryLimitMb`): `reports.render.failed`, reason `time`,
  `memory` or `browser`. The time limit of the run (§5) counts as well. The limits of the browser library (30 s for a new page, for the fonts and
  for the print) are off, so that a document that is only slow is not cut; one in it, for the frames of a new page, cannot be set.
- **A browser that hangs is told from a slow one by its life, not by a clock**: for 10 s it does not answer, or it and its processes use less than
  5 % of one processor although an answer is due. A browser that says nothing for 30 s at its start hangs too. It is ended with its
  processes and its folder, and the document is made once more with a new browser and an empty profile, within the same 120 s. Never a third time, and not
  when something was written, when the run was cancelled, or after the memory limit or another error. The second is not ended
  by this rule but has the time that is left, since a very busy machine looks the same. When it does not end in time the reason is `browser`, not `time`: the document
  is not too long. The log names the step (`start`, `page`, `document`, `print`), the sign and how long. A start that hung makes PDF unavailable only when the
  second start hung or failed too.
- Fonts: Noto Sans (Latin, Greek, Cyrillic) and Noto Sans Arabic (OFL) are in the document. Other scripts use the fonts of the server.

### 6.4 XLSX and CSV

Every data set is there once, whatever shows it, with the columns that have values; the key figures are a data set of their own.

- XLSX: a sheet with the parameters and a sheet per data set (names from the titles, ≤ 31 characters, different), frozen header, filter, right
  to left for Arabic. Numbers, times (in the report's zone) and durations are values with a format. **Text is always text**, whatever it begins
  with. At most 250,000 values, because a workbook is held in memory (about 50 MB): what is left out is said.
- CSV: a file per data set, a ZIP file for several; RFC 4180, UTF-8 with BOM, written row by row. For programs: numbers with a point,
  durations in seconds, shares from 0 to 1, ISO 8601 times with offset. Text that a spreadsheet would run as a formula gets an apostrophe
  (`CsvText.Field` in Kernel, also used by the exports of events and audit).

## 7. Standard templates and BI views (T5.06)

Standard templates (keys `std.*`): `std.alarmStatistics`, `std.operatorPerformance`, `std.deviceAvailability`, `std.accessSummary`,
`std.intrusionSummary` (needs the calendar of the opening hours), `std.commandReport`, `std.shiftReport`, `std.auditReport`: JSON in
`Internal/Standard`, texts in en, fr, ar, reference documents in the tests.

### 7.1 Views for BI tools

Tools such as Power BI or Grafana read the database itself, through the views of the schema `wp_bi` and as the user `watchpoint_bi`.

**The views are a contract.** Their names start with a version: a column is added at the end only, and what breaks a report becomes `v2_` views beside
these. RPT-I-019 compares this table with the database.

| View | Column | Type | What it is |
|---|---|---|---|
| `v1_alarm_timeline` | `id` | uuid | The step |
| `v1_alarm_timeline` | `time` | timestamp with time zone | When it was |
| `v1_alarm_timeline` | `alarm_id` | uuid | The alarm, `v1_alarms.id` |
| `v1_alarm_timeline` | `kind` | text | What happened, such as `alarm.acknowledged` |
| `v1_alarms` | `id` | uuid | The alarm |
| `v1_alarms` | `raised_at` | timestamp with time zone | When it was raised |
| `v1_alarms` | `rule_id` | uuid | Its rule |
| `v1_alarms` | `rule_key` | text | The key of the rule |
| `v1_alarms` | `source_kind` | text | `device`, `server`; empty for an alarm of the system |
| `v1_alarms` | `source_id` | uuid | The device or server |
| `v1_alarms` | `source_name` | text | Its name at that time |
| `v1_alarms` | `location_id` | uuid | The location at that time, `v1_locations.id` |
| `v1_alarms` | `type_id` | text | The type of the device |
| `v1_alarms` | `state` | text | `active`, `acknowledged`, `activeResolved`, `resolved`, `closed`, `shelved` |
| `v1_alarms` | `priority_initial` | integer | The priority when it was raised, 1 to 1000 |
| `v1_alarms` | `priority` | integer | The priority now, or at the end |
| `v1_alarms` | `occurrences` | integer | How often it occurred |
| `v1_alarms` | `last_occurrence_at` | timestamp with time zone | The last time |
| `v1_alarms` | `acknowledged_at` | timestamp with time zone | The first acknowledgement |
| `v1_alarms` | `resolved_at` | timestamp with time zone | When the cause was gone |
| `v1_alarms` | `closed_at` | timestamp with time zone | When it was closed |
| `v1_alarms` | `false_alarm` | boolean | Whether it was closed as a false alarm; empty when nobody said |
| `v1_alarms` | `escalation_level` | integer | How far it was escalated |
| `v1_audit` | `id` | bigint | The record |
| `v1_audit` | `occurred_at` | timestamp with time zone | When it was |
| `v1_audit` | `action` | text | What was done, such as `identity.signIn` |
| `v1_audit` | `outcome` | text | `success`, `failure`, `denied` |
| `v1_audit` | `severity` | text | `normal`, `sensitive`, `critical` |
| `v1_commands` | `id` | uuid | The command |
| `v1_commands` | `requested_at` | timestamp with time zone | When it was asked for |
| `v1_commands` | `group_id` | uuid | The same for the commands that were asked for together |
| `v1_commands` | `device_id` | uuid | The device |
| `v1_commands` | `device_name` | text | Its name at that time |
| `v1_commands` | `command` | text | The command, such as `door.unlock` |
| `v1_commands` | `issued_by` | text | The kind of who asked: a user, an automation… |
| `v1_commands` | `risk` | text | `normal`, `sensitive`, `critical` |
| `v1_commands` | `priority` | text | `critical`, `high`, `normal`, `background` |
| `v1_commands` | `state` | text | `requested`, `rejected`, `awaitingApproval`, `queued`, `dispatched`, `succeeded`, `failed`, `timedOut`, `expired`, `cancelled`, `verified`, `unverified` |
| `v1_commands` | `failure` | text | The kind of the failure |
| `v1_commands` | `queued_at` | timestamp with time zone | When it was queued |
| `v1_commands` | `dispatched_at` | timestamp with time zone | When it was sent |
| `v1_commands` | `completed_at` | timestamp with time zone | When it was over |
| `v1_commands` | `verified_at` | timestamp with time zone | When its effect was seen |
| `v1_commands` | `attempts` | integer | How often it was sent |
| `v1_devices` | `id` | uuid | The device |
| `v1_devices` | `name` | text | Its name |
| `v1_devices` | `type_id` | text | Its type |
| `v1_devices` | `server_id` | uuid | The server it belongs to |
| `v1_devices` | `server_name` | text | The name of that server |
| `v1_devices` | `parent_id` | uuid | The device it is a part of |
| `v1_devices` | `location_id` | uuid | Its location, `v1_locations.id` |
| `v1_devices` | `enabled` | boolean | Whether it is in use |
| `v1_devices` | `maintenance` | boolean | Whether it is in maintenance |
| `v1_devices` | `orphaned` | boolean | Whether its server does not know it any more |
| `v1_devices` | `created_at` | timestamp with time zone | Since when it is known |
| `v1_events` | `id` | uuid | The event |
| `v1_events` | `time` | timestamp with time zone | When Watchpoint got it |
| `v1_events` | `kind` | text | What happened, such as `doorPosition.forced` |
| `v1_events` | `category` | text | `device`, `health`, `system`, `operator`, `alarm`, `command` |
| `v1_events` | `severity` | text | `unknown`, `normal`, `normalActive`, `warning`, `offline`, `fault`, `alarm` |
| `v1_events` | `source_time` | timestamp with time zone | The time the device gave |
| `v1_events` | `source_kind` | text | `device`, `server`; empty for an event of the system |
| `v1_events` | `source_id` | uuid | The device or server |
| `v1_events` | `source_name` | text | Its name at that time |
| `v1_events` | `server_id` | uuid | Its server |
| `v1_events` | `location_id` | uuid | Its location at that time |
| `v1_events` | `type_id` | text | Its type |
| `v1_events` | `fields` | jsonb | The other values, `{ "name": value }`, without what is personal; empty for a note |
| `v1_locations` | `id` | uuid | The location |
| `v1_locations` | `parent_id` | uuid | The one it is a part of |
| `v1_locations` | `name` | text | Its name in the main language |
| `v1_locations` | `kind` | text | Its kind, such as `building` |
| `v1_locations` | `depth` | integer | 0 for the site, 1 below it… |

**No personal data.** The password is shared and no person stands behind it, so nobody's `operate.personalData.view` can be asked, and there is no
setting that adds the data. The split of HIS §5 decides: what is in `personal` and `person_refs`, the fields that refer to a person and those of
`wp_history.personal_fields` (HIS §12) are not in the views. Neither are ids of users, texts that people typed (notes, reasons, closing reports) and the
values of commands. Whoever has the password sees the whole site: permissions of users do not apply. Names of devices and locations are shown as they
are, and one can contain the name of a person. The page says both.

Known limit: a field that becomes personal later, by an update or a new integration, is left out from the moment `wp_history.personal_fields` has it.
Until then the rows written before show it in `fields`.

**Who makes them.** A service of the node (`BiViews`) and not a migration: the tables of the history and the audit trail are made after the start, and a
database that refuses the views must not stop a node. It tries every 10 s until all is there (log 3280), then looks every 10 minutes. A program that is
older than the database leaves the views as they are (STO §6.3).

- The comment of the schema is a hash of the scripts that made the views. While it fits, a round does not touch them: making a view waits for everybody who
  reads it (a query, a backup) and holds up everybody who comes after. Views of another version that are being read stay until the next round, 10 s
  later; that is no failure, and a new password does not wait for it.
- PostgreSQL refuses to drop a column that a view reads, or to change its type. When a migration of the registry, or the script of the history or the audit
  trail, fails for that reason, the views `wp_bi.v*` are dropped, with what others have built on them, and it runs once more (STO §6.3). The next round makes
  the views again, with the rights of the role: at once after a start, 10 minutes later at most.
- A backup with `pg_dump` has the views, but neither the role nor its password: roles belong to the server. After a restore on another server the access is off.
- When the stores are in different databases, each has the views of its own.

**The role**
- It is made with the first password, so a site without BI has no role. It gets `USAGE` on `wp_bi` and `SELECT` on each view by name, never on "all
  tables": what a later version adds is not readable. The views run with the rights of their owner (`security_barrier`).
- 10 connections at most. `statement_timeout` 60 s, 10 minutes idle in a transaction and `default_transaction_read_only` are set for its sessions; who is
  signed in can change these three.
- PostgreSQL lets everybody make temporary tables, large objects and, in a database from before version 15, tables in `public`; TimescaleDB lets
  everybody start jobs. Where the role is, this is taken away from everybody: temporary tables when the node owns the database, large objects and jobs
  when it is a superuser. On a managed database the commands of the page do it; until they are run these two stay possible. While the role is there and
  can do one of them (PostgreSQL is asked), the page says so and has the command (`close`).
- Other users of the same database lose these rights too, unless they have them by name or own the database: `TEMPORARY` on the database, `CREATE` on the
  schema `public`, `EXECUTE` on `lo_creat`, `lo_create`, `lo_from_bytea` and TimescaleDB's `add_job`. The page says it before the access is switched on. The
  node gets `TEMPORARY` by name and uses none of the others; the jobs of TimescaleDB that are there go on, and backup and restore work (RPT-I-025).
- What is left: like every user of the server it can read the names of tables and columns in the catalogue, and use advisory locks.
- There is one role for each PostgreSQL server. Two sites on the same server share it and its password.
- A role `watchpoint_bi` that can do more (a superuser, a member of another role, an owner, a right on a table, a
  column, a schema, a function… given to it by name) gets neither the views nor a password:
  `reports.bi.role_unsafe`.

**The password** (`System → Access for BI tools`, permission `admin.bi.manage`)
- The node makes it: 43 letters and digits. It is in one answer (`no-store`, without `Idempotency-Key`, which would store it) and nowhere else. PostgreSQL gets
  its SCRAM verifier, made by the node, so that its log does not have the password either.
- Of two administrators at once only one gets a password: the request carries the `version` that the page has shown, every change makes another (the comment of the
  role, so it holds in a cluster too), and the second request is refused with `reports.bi.changed`. A password whose answer never arrived is made anew.
- A new password and *Switch off* end the open connections. Without a password nobody can sign in with the role.
- `reports.biPasswordSet`, `reports.biPasswordRenewed` and `reports.biDisabled` are in the audit trail (critical) before anything changes, and once more as a
  failure when it failed.
- **The node may not make roles** (a managed database): the page has the commands for an administrator, for `psql`, which sends a verifier only. The node then
  gives the role its views by itself. Changes that are made so are not in the audit trail of Watchpoint.

## 8. Schedules and delivery (T5.07)

A schedule makes a report at set times for up to 20 users: `(Id, Owner, Name, Template, Parameters, Trigger, Formats, Culture?, TimeZone,
Recipients, Contacts, Attach, Enabled, Version)`. The trigger is one of:

- `{ "type": "cron", "expression": "0 6 * * *" }`: 5 fields (Cronos) in the time zone of the schedule, at most one report per hour
  (`reports.schedule.invalid`: `cron`, `never`, `too_often`);
- `{ "type": "calendar", "calendar": "<key>", "edge": "start" | "end" }`: when a period of a calendar starts or ends, such as a shift.

**Rights**
- With `reports.schedule` a person has reports made for oneself (at most 50 schedules). Reports for other people, and the schedules of
  everybody, need `reports.schedule.manage` as well.
- **Each recipient gets a run of their own, made with their own rights** (§6.1). Who has no right on the data gets nothing; the runs of the
  schedule say so to its owner, without the files of the others.
- **The owner answers for the schedule.** When it is due, the owner must still be allowed to have it: enabled, with the permissions above and
  those of every source. Otherwise the schedule stops (`reports.schedule.owner_rights`, in the audit trail); it is switched on again by hand.
- **Who changes a schedule becomes its owner**, unless only `enabled` changes: nobody decides what is made with the rights of somebody else.
- Creating, changing, deleting and stopping are in the audit trail (`reports.scheduleCreated`, `…Changed`, `…Deleted`, `…Stopped`).

### 8.1 Relative ranges

Time range parameters accept relative values resolved for the time the schedule is due, in its time zone:
`today`, `yesterday`, `previousHours:N`, `previousDays:N`, `previousWeek` (ISO), `previousMonth`,
`previousQuarter`, `previousYear`, `monthToDate`, `previousCalendarPeriod:<calendarKey>` (last
completed active period of a calendar — shift reports). DST-safe (NodaTime local dates).

A calendar in a trigger or in a range is in use (SCH §7.1): it is neither deleted nor renamed. A template does not name one (`calendar`); it is
chosen for the report. Without a period that ended in the last 61 days there is no report (`reports.parameter.invalid`, `no_period`).

### 8.2 Running and delivery

- The triggers are those of SCH (owner `reports`), fired on one node. What was missed is made up for **once**: the last time that is younger than
  24 h, with its own range. A new time counts from when it was set (in a cluster within a minute), a schedule that was off from when it was switched on.
- When it is due, one row of `runs` per recipient is added, all together. The index on schedule, time and reader lets only one node in, so a
  time that SCH brings twice makes one report. If the reports of the time before are not all made yet, this time is left out (`reports.busy`).
- The rows wait in the database, so many schedules at 06:00 do not refuse each other, and they take no place from the queue of the people (§6.1).
  The node that holds the lease `reports.schedules` makes them one after the other. A node that stops leaves them to the next one; a report that was begun three
  times ends with `reports.interrupted`.
- In a cluster every node may make them: install the PDF browser (§6.3) on each.
- While the licence restricts the site (LIC §10) no schedule makes reports: its time is left out (`reports.schedule.paused`) and not made up for.
  "Run now" goes on.
- `problemCode` of a schedule says why there was no report the last time. A template that does not exist does not stop it.

### 8.3 Delivery

The node that made a report hands the messages to NOT (kind `report.ready`), one request per person.

- **Users** get a link to the page of their run (`/reports/runs/{id}`) by the channels they chose. With `attach` the files come by e-mail as well, up to
  10 MB together, else only the link. An attachment stays in the mailbox when a right is taken away: the screen says so next to the choice.
- **External contacts** (`contacts`, with the users at most 20) get the files of **the owner's report** by e-mail, without a link. They need
  `reports.schedule.manage`, and the owner needs the rights at the time of the run and still when it is sent. Never for a template with a sensitive source or
  about persons (`reports.delivery.personal_data_external`): this is asked when the schedule is saved, when it is due, and of the files before they leave. More than 10 MB is not sent
  (`reports.delivery.too_large`). Each send is in the audit trail before it leaves (`reports.sentExternal`: owner, run, contact, names of the files).
- **Once, and again rather than never.** `runs.delivered_at` is set when NOT has stored the messages. What a node did not finish is asked for again by the next one; the id of
  a request follows from the run and the person, so NOT sends it once (NOT §4). A message that cannot be stored waits and keeps no other back;
  a day after the report was made it is given up (`reports.delivery.not_sent`) and the owner is told.
- **The owner is told** (`report.failed`), at most once a day per schedule, when a report was not made, not for everybody, or did not reach a contact. While the licence pauses the schedules nobody is told.
- **Who holds `reports.schedule.manage` is told**, and the owner, when a schedule stops (`report.stopped`).

A schedule can write its files into a folder as well: §8.6.

### 8.4 UI (T5.07)

Operation side (`operation/src/reports`): the entry **Reports** of the navigator (`reports.run`) opens three lists.

- **Make a report** (`/reports`, `/reports/templates/{key}`): the reports whose data the person may see; a field for each parameter, the
  formats of this node (one that is missing says why), a preview and the files. A needed value that is missing is named, and nothing can be started.
- **The preview is shown in a frame with an empty `sandbox`**: no script, no form, no window, an origin of its own; the content policy of the application and
  that of the document (§6.2) both hold in it.
- **My reports** (`/reports/runs`, `/reports/runs/{id}`): what was asked for or came from a schedule, with its files or why there are none. The links of the messages (§8.3) lead here.
- **Schedules** (`/reports/schedules`, `…/{id}`, `…/new/{template}`; `reports.schedule`): when (a day of the week or month, a period of a calendar, or an
  expression), the parameters, the formats, and what it made. Fixed dates are not offered, because every report would be the same. Only with
  `reports.schedule.manage`: the schedules of everybody, and people to choose by name, users and contacts, and an export folder (§8.6). A contact without an e-mail address cannot be chosen.
- The choice to attach the files says that they stay in the mailbox. A schedule of somebody else says that who changes it becomes its owner. What
  somebody else saved meanwhile is not overwritten.
- Devices are chosen by name among those the person sees. Users and groups are offered only with `reports.operators`; without it the field says so.

### 8.5 Template editor (T5.07)

Configuration side (`configuration/src/reports`): **Report templates** (`/config/report-templates`, `config.reports.view`) lists the templates of the site and the
standard ones. A standard one is changed as a copy, which gets a key of the site (`std.x` → `site.x`). Templates are changed in a draft (UIF §5), never by a quick edit.

- **What is asked** (parameters), the **content** (blocks) and the paper. Blocks, figures, columns and parameters are ordered by dragging, with Alt+↑/↓ on the
  handle or with buttons; a move is announced. A group holds blocks of its own, at most 3 deep.
- **Data**: a source of the catalogue; each argument is taken from a parameter of its kind, has a fixed value or is not set. A new source takes the parameters of the
  same name and kind, and what still fits stays. Columns are offered from the source, numbers only where something is measured. A sensitive source says so.
- **The preview** is made again 0.8 s after the last change, one at a time, with values to try. It is the document of the server, made with the **rights of
  who edits** and audited as any other run, in the frame of §8.4: a text of the template is never markup (§6.2). While the template is not complete, the last
  preview stays and the reason is shown.
- The problems of the server (§4) stand at the block, the data or the field they are about, in words.
- The property of `property.series` is chosen among the numeric ones that the types of the devices have and the history keeps. When the devices are asked,
  those the preview is tried with say which. Choosing persons says what it means for the report (§5).

### 8.6 Export folder (#943)

A schedule can write the files of **the owner's report** into a folder: a local one, or a share the operating system has mounted.

- **The folders stand in the settings of the node**, name and full path: `Reports:Export:Folders:<name>`. The node writes there with its own rights, so the
  interface shows and takes names only; a path is in no answer, no audit entry and no health text. A schedule names one; `reports.schedule.manage` is needed for that.
- **The rule for personal data of §8.3 holds here too**: no template with a sensitive source or about persons (`reports.delivery.personal_data_external`), and the owner needs
  the rights, when the schedule is saved, when it is due and before the files are written. In the folder nobody asks who reads the file, a right that is taken
  away changes nothing, no retention removes it and no trail says who opened it.
- **Names** come from a pattern of at most 100 characters: text with `{schedule}`, `{template}`, `{date}` and `{time}` (when the report was due, in its time
  zone), `{schedule} {date}` when nothing is said. The result is one name and never a way: what separates folders, control characters and what Windows does not allow are replaced on every
  system, a device name of Windows (`CON`, `NUL`…) gets a `_`, and it has at most 200 bytes. A pattern with an unknown placeholder or a character a name may not have is refused (`reports.export.pattern_invalid`).
- **A file appears complete or not at all**: it is written under a hidden name (`.watchpoint-….tmp`), flushed, and then gets its own (`FinalName`, STO §7.6); the folder is flushed
  before the report counts as exported. What a node that was
  stopped left behind is removed after a day.
- **Nothing is overwritten.** Is there another file of that name, the new one is called `name (2)`, and the log and the audit entry say so. A file
  with the same content under that name is this report already, and is not written again. Linux and Windows refuse the name in the same step in which it is given; on a share that cannot do this, the
  node looks first and then gives the name: in the moment between, another program could take it.
- **A folder that does not work** (gone, not writable, less than 50 MB free, or no answer in 30 s for a look and in 5 minutes for the files, `Reports:Export:Timeout`) is a warning in
  health (HLT §5), looked at every 5 minutes; the owner of each schedule with a report for it is told, at most once a day. It is tried again every 5 minutes for a day. Each folder has a
  queue of its own, apart from making the reports and from the messages: it holds up neither them nor another folder.
- **In a cluster** the node with the lease `reports.export` writes, whichever node made the report. So each node has the same names in its settings, and they lead to the same share. A node
  without a name that a schedule uses says so in health, and to the owner when it is the one that writes.
- Each report that is written is in the audit trail before its files get their names: `reports.exported` (owner, run, template, names of the files, name of the folder).

Permissions added to RGT catalogue: `reports.run` (None), `reports.operators` (None; Sensitive), `reports.schedule` (None — own
schedules), `reports.schedule.manage` (None), `config.reports.view/edit` (None),
`admin.bi.manage` (None; Sensitive).

## 9. Data and API

Tables `wp_reports`: `templates` (id, key, document, row_version), `schedules` (id, owner, document, enabled, armed_at, last_run_at, problem, notice,
row_version), `runs` (id, template, template_version, reader, node, parameters, culture, time_zone, status, queued_at, started_at, finished_at,
outputs, rows, error, schedule, scheduled_at, formats, attempt, delivered_at, to_export). The next time of a schedule is computed, not stored.

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/report-templates`, `{key}` | `reports.run` | Templates the user can run (all data sources permitted). They are changed in drafts (CFG) |
| `GET /api/v1/report-template-documents`, `{id or key}` | `config.reports.view` | The templates of the site and the standard ones, as they are stored |
| `POST /api/v1/report-template-documents/preview` `{ document, parameters?, culture?, timeZone? }` | `config.reports.edit` and `reports.run` | `{ html }` of a template that is not saved |
| `GET /api/v1/report-data-sources` | `config.reports.edit` | Catalogue with schemas |
| `GET /api/v1/report-formats` | `reports.run` | `{ items: [{ format, available, reason? }] }` for this node |
| `POST /api/v1/reports/preview` `{ template, parameters, culture?, timeZone? }` | `reports.run` | `{ html }`, tables cut at 200 rows; to be shown in a sandboxed frame |
| `POST /api/v1/reports/runs` `{ template, formats, parameters?, culture?, timeZone? }` | `reports.run` | → job; result `{ run, outputs }` |
| `GET /api/v1/reports/runs`, `{id}` | `reports.run` (own); `?all=true` and those of others: `admin.audit.view`, without their files | |
| `GET /api/v1/report-schedules`, `{id}` | `reports.schedule` (own); `?all=true` and those of others: also `reports.schedule.manage` | With `nextRunAt`, `lastRunAt`, `problemCode` |
| `POST /api/v1/report-schedules`, `PUT` and `DELETE …/{id}` | same; recipients other than oneself, and contacts: also `reports.schedule.manage` | `PUT` with `If-Match`; `DELETE` leaves the reports that are made |
| `GET /api/v1/report-schedules/recipients` | `reports.schedule.manage` | Enabled persons and contacts to choose: `{ kind, id, name, hasEmail? }`, by a part of the name (`text`) or by `id` (≤ 100), in pages. Addresses are neither shown nor searched |
| `GET /api/v1/report-schedules/folders` | `reports.schedule.manage` | `{ items: [{ name, problemCode }] }`: the export folders of the node that answers, never their paths |
| `GET /api/v1/report-people` and `…/groups` | `reports.operators` | Persons, also disabled ones, and user groups to choose: `{ id, name }`, by a part of the name (`text`) or by `id` (≤ 100), in pages |
| `GET /api/v1/report-calendars` | `reports.run` | `{ items: [{ key, name }] }` for ranges and schedules |
| `POST /api/v1/report-schedules/{id}/run-now` | same | `202 { runs }`, also when it is off |
| `GET /api/v1/report-schedules/{id}/runs` | same | The latest 100 runs, without the files of others |
| `GET /api/v1/reports/bi` | `admin.bi.manage` | `{ role, enabled, version, databases: [{ host, port, name, viewsReady, roleExists, enabled, roleUnsafe, canManage, connections, commands?, close? }] }` (§7.1) |
| `POST /api/v1/reports/bi/password` | `admin.bi.manage` | `{ version }` → `{ password }`, a new one, shown only in this answer |
| `DELETE /api/v1/reports/bi/password` | `admin.bi.manage` | Switches the access off |

## 10. Errors, observability

Errors: `reports.template.invalid`, `reports.template.not_found`, `reports.datasource.unknown`,
`reports.datasource.forbidden` (args source), `reports.parameter.invalid`, `reports.timeout`, `reports.busy`, `reports.queue_full`,
`reports.run.not_found`, `reports.interrupted`,
`reports.pdf.unavailable`, `reports.render.failed` (args reason), `reports.schedule.owner_rights`,
`reports.schedule.not_found`, `reports.schedule.invalid` (args reason), `reports.schedule.too_many`, `reports.schedule.calendar_unknown`, `reports.schedule.paused`, `reports.delivery.personal_data_external`,
`reports.delivery.too_large`, `reports.delivery.not_sent`, `reports.export.folder_not_allowed` (args folder),
`reports.export.pattern_invalid`, `reports.export.folder_missing`, `reports.export.not_writable`, `reports.export.full`, `reports.export.too_slow`, `reports.export.failed`,
`reports.bi.not_allowed` (409), `reports.bi.changed` (409), `reports.bi.role_unsafe` (409), `reports.bi.not_ready` (503), `reports.bi.failed` (503).

| EventId | Level | Message |
|---|---|---|
| 3250 | Information | Report {Template} run {RunId} by {Identity}: {Formats} in {ElapsedMs} ms ({Rows} rows) |
| 3251 | Warning | Report run {RunId} failed: {Error} |
| 3260 | Warning | The PDF browser does not start ({Reason}); there is no PDF. It said: {Words} |
| 3261 | Warning | The PDF browser failed ({Reason}) |
| 3262 | Warning | The PDF browser was ended ({Reason}) |
| 3276 | Warning | The PDF browser hangs in the step {Step}: {Sign} for {Seconds} s |
| 3277 | Warning | The folder {Folder} of the PDF browser could not be deleted |
| 3278 | Warning | The PDF is tried once more with a new browser |
| 3270 | Information | Scheduled report {Schedule} delivered to {Recipients} recipients |
| 3271 | Warning | Schedule {Schedule} stopped: its owner {Owner} does not have the rights for it |
| 3272 | Warning | Schedule {Schedule} made no report for {ScheduledAt}: {Reason} |
| 3273 | Error | The reports of the schedules could not be made; trying again |
| 3274 | Warning | The time of a changed schedule counts only from the next minute on |
| 3275 | Error | The message about {Id} (a run or a schedule) could not be sent; trying again for a day |
| 3280 | Warning | The views for BI tools could not be made in the database {Database}; trying again |
| 3281 | Warning | The access for BI tools could not be read or changed |
| 3282 | Warning | The export folder {Folder} does not work: {Problem} (with the exception, and so the path; that stands in the log only) |
| 3283 | Information | Schedule {Schedule}: {File} written to the export folder {Folder} |
| 3284 | Warning | Schedule {Schedule}: written as {File} to the export folder {Folder}, because another file has the name {Name} |
| 3285 | Error | The reports for the export folders could not be written; trying again |
| 3286 | Warning | The export folders could not be looked at; trying again |

Metrics: `watchpoint.reports.runs` (counter: template, outcome), `watchpoint.reports.duration`
(histogram).

## 11. Tests

| Id | Test |
|---|---|
| RPT-U-001 | Template validation: sources, arguments, columns, chart field types, parameters, nesting |
| RPT-U-002 | Parameter resolution and validation incl. defaults |
| RPT-U-003 | Data binding deduplication and parallel execution limit |
| RPT-U-004 | Each data source: argument schema, output columns, permission declared (catalogue test) |
| RPT-U-005 | alarms.stats from aggregates matches raw computation fixture |
| RPT-U-006 | operators.performance computations (mean, p90) |
| RPT-U-007 | devices.availability offline durations across range boundaries |
| RPT-U-008 | access.summary masking without personal data permission |
| RPT-U-009 | intrusion.summary late/missed arming vs calendar |
| RPT-U-010 | Rights: identity scope filters every data source |
| RPT-U-011 | Data source forbidden → error naming the source |
| RPT-U-012 | Row limits and truncation warnings |
| RPT-U-013 | Timeouts per source and per report |
| RPT-U-014 | HTML renderer encodes values; Markdown safe mode |
| RPT-U-015 | Culture/time-zone formatting en/fr/ar; RTL document |
| RPT-U-016 | SVG charts: bar, stacked, line, area, pie, heatmap golden SVGs; RTL mirroring; accessibility titles |
| RPT-U-017 | KPI comparison to previous period |
| RPT-U-018 | Group blocks repeat per value |
| RPT-U-019 | PDF: nothing is loaded and nothing runs |
| RPT-U-020 | PDF: a browser per document that leaves nothing; ended after its time or memory; not used without its sandbox |
| RPT-U-021 | PDF page setup, header/footer, fonts embedded (Arabic shaping) |
| RPT-U-022 | XLSX: sheets naming, typed cells, filters, frozen header, parameters sheet, RTL |
| RPT-U-023 | CSV: RFC 4180 quoting, BOM option, zip for several data sets |
| RPT-U-024 | Outputs stored in FIL with metadata and retention |
| RPT-U-025 | Run records and audit for sensitive templates |
| RPT-U-026 | Standard templates validate and render golden HTML snapshots |
| RPT-U-027 | Standard template labels coverage en/fr/ar |
| RPT-U-028 | Preview limited to 200 rows |
| RPT-U-029 | BI views: every script makes versioned views only, and names nothing personal; the verifier of a password is the one PostgreSQL makes |
| RPT-U-030 | Template CFG object type (validate/prepare/complete) |
| RPT-U-031 | Relative ranges for each kind incl. DST transitions |
| RPT-U-032 | previousCalendarPeriod with SCH fake calendar |
| RPT-U-033 | Cron and calendar edge triggers |
| RPT-U-034 | Missed runs caught up once (< 24 h) |
| RPT-U-035 | Owner rights check and failure notification |
| RPT-U-036 | Delivery: attachments ≤ 10 MB else link |
| RPT-U-037 | External contacts refused for personal data templates |
| RPT-U-038 | Export folder allow-list, path pattern, retries |
| RPT-U-039 | Schedules API own vs manage permission |
| RPT-U-040 | Run-now |
| RPT-U-041 | UI: run dialog parameters form per kind; period and locations: RPT-U-056, devices and persons: RPT-U-069, RPT-U-070 |
| RPT-U-042 | UI: preview iframe sandboxed (no scripts): tested as RPT-U-056 and RPT-U-063 |
| RPT-U-043 | UI: template editor block operations and validation display: tested as RPT-U-062 and RPT-U-064 |
| RPT-U-044 | UI: data source picker with argument forms: tested as RPT-U-065 and RPT-U-069 |
| RPT-U-045 | UI: schedules list and editor: tested as RPT-U-058 and RPT-U-059 |
| RPT-I-001 | Seeded history (1 month simulator data) → each standard template in all formats; values match SQL reference queries. A month and the one before it, written by the test; HTML, XLSX and CSV of all eight. PDF is printed from the same document as HTML (RPT-I-002) |
| RPT-I-002 | PDF generation with real Chromium in CI (Linux) for Arabic and French reports; text extractable: whole words, as a reader takes them out |
| RPT-I-003 | BI role can read the views and nothing else: no base table, no other schema, no writing, no function that gives more; also after a later migration |
| RPT-I-004 | A scheduled report through a real host reaches a user and an external contact by e-mail (Mailpit) with its files |
| RPT-I-005 | Performance: alarm statistics for 1 year, 5,000 devices in < 30 s: the whole report through a host, with a million alarms |

## 12. Tasks

| Task | Sections | Tests |
|---|---|---|
| T5.06 | §4–§7, §9–§10 | RPT-U-001…RPT-U-030, RPT-I-001…RPT-I-003 |
| T5.07 | §8 | RPT-U-031…RPT-U-045, RPT-I-004, RPT-I-005 |
