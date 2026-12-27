-- History tables (spec HIS §4). Idempotent; run by PostgresHistoryStore.EnsureSchemaAsync, not by EF migrations.
-- /*PARTITION*/ is replaced by PARTITION BY RANGE (time) without TimescaleDB, and by nothing with it (hypertables follow).
CREATE SCHEMA IF NOT EXISTS wp_history;

CREATE TABLE IF NOT EXISTS wp_history.events (
  time           timestamptz NOT NULL,
  id             uuid        NOT NULL,
  seq            bigint      NOT NULL,
  kind           text        NOT NULL,
  category       smallint    NOT NULL,
  severity       smallint    NOT NULL,
  source_time    timestamptz NULL,
  entity_id      uuid        NULL,
  entity_kind    smallint    NULL,
  server_id      uuid        NULL,
  location_id    uuid        NULL,
  location_ids   uuid[]      NULL,
  type_id        text        NULL,
  tag_keys       text[]      NULL,
  origin_type    smallint    NOT NULL,
  origin_id      uuid        NULL,
  payload        jsonb       NOT NULL,
  personal       jsonb       NULL,
  person_refs    text[]      NULL,
  title_key      text        NOT NULL,
  title_args     jsonb       NOT NULL,
  source_name    text        NULL,
  location_names text[]      NULL,
  correlation    jsonb       NULL,
  UNIQUE (id, time)
) /*PARTITION*/;
CREATE INDEX IF NOT EXISTS events_time_id ON wp_history.events (time DESC, id DESC);
CREATE INDEX IF NOT EXISTS events_entity_time ON wp_history.events (entity_id, time DESC);
CREATE INDEX IF NOT EXISTS events_kind_time ON wp_history.events (kind, time DESC);
CREATE INDEX IF NOT EXISTS events_location_ids ON wp_history.events USING gin (location_ids);
CREATE INDEX IF NOT EXISTS events_person_refs ON wp_history.events USING gin (person_refs);

CREATE TABLE IF NOT EXISTS wp_history.alarms (
  time               timestamptz NOT NULL,
  id                 uuid        NOT NULL,
  seq                bigint      NOT NULL DEFAULT 0,
  rule_id            uuid        NOT NULL,
  rule_key           text        NOT NULL,
  rule_version       bigint      NOT NULL,
  source_id          uuid        NULL,
  source_kind        smallint    NULL,
  source_name        text        NULL,
  location_id        uuid        NULL,
  location_ids       uuid[]      NULL,
  type_id            text        NULL,
  tag_keys           text[]      NULL,
  state              smallint    NOT NULL,
  priority_initial   int         NOT NULL,
  priority_final     int         NOT NULL,
  count              int         NOT NULL,
  last_occurrence_at timestamptz NOT NULL,
  acknowledged_at    timestamptz NULL,
  acknowledged_by    uuid        NULL,
  resolved_at        timestamptz NULL,
  closed_at          timestamptz NULL,
  closed_by          uuid        NULL,
  report             text        NULL,
  "owner"            jsonb       NULL,
  escalation_level   int         NOT NULL,
  procedure_id       uuid        NULL,
  procedure_version  bigint      NULL,
  false_alarm        boolean     NULL,
  generation         int         NOT NULL DEFAULT 0,
  UNIQUE (id, time)
) /*PARTITION*/;
CREATE INDEX IF NOT EXISTS alarms_time_id ON wp_history.alarms (time DESC, id DESC);
CREATE INDEX IF NOT EXISTS alarms_rule_time ON wp_history.alarms (rule_id, time DESC);
CREATE INDEX IF NOT EXISTS alarms_source_time ON wp_history.alarms (source_id, time DESC);
CREATE INDEX IF NOT EXISTS alarms_location_ids ON wp_history.alarms USING gin (location_ids);

CREATE TABLE IF NOT EXISTS wp_history.alarm_timeline (
  time           timestamptz NOT NULL,
  alarm_id       uuid        NOT NULL,
  record_id      uuid        NOT NULL,
  kind           text        NOT NULL,
  actor_user     uuid        NULL,
  actor_session  uuid        NULL,
  client_kind    smallint    NULL,
  body           jsonb       NOT NULL,
  UNIQUE (record_id, time)
) /*PARTITION*/;
CREATE INDEX IF NOT EXISTS alarm_timeline_alarm_time ON wp_history.alarm_timeline (alarm_id, time);

CREATE TABLE IF NOT EXISTS wp_history.commands (
  time          timestamptz NOT NULL,
  id            uuid        NOT NULL,
  seq           bigint      NOT NULL DEFAULT 0,
  group_id      uuid        NULL,
  device_id     uuid        NOT NULL,
  device_name   text        NULL,
  location_ids  uuid[]      NULL,
  path          text        NOT NULL,
  arguments     jsonb       NOT NULL,
  issuer        jsonb       NOT NULL,
  issuer_user   uuid        NULL,
  reason        text        NULL,
  risk          smallint    NOT NULL,
  priority      smallint    NOT NULL,
  state         smallint    NOT NULL,
  failure       jsonb       NULL,
  queued_at     timestamptz NULL,
  dispatched_at timestamptz NULL,
  completed_at  timestamptz NULL,
  verified_at   timestamptz NULL,
  attempt       int         NOT NULL,
  approval      jsonb       NULL,
  correlation   jsonb       NULL,
  generation         int         NOT NULL DEFAULT 0,
  UNIQUE (id, time)
) /*PARTITION*/;
CREATE INDEX IF NOT EXISTS commands_time_id ON wp_history.commands (time DESC, id DESC);
CREATE INDEX IF NOT EXISTS commands_id ON wp_history.commands (id);
CREATE INDEX IF NOT EXISTS commands_device_time ON wp_history.commands (device_id, time DESC);
CREATE INDEX IF NOT EXISTS commands_issuer_time ON wp_history.commands (issuer_user, time DESC);

CREATE TABLE IF NOT EXISTS wp_history.property_changes (
  time        timestamptz NOT NULL,
  device_id   uuid        NOT NULL,
  path        text        NOT NULL,
  v_num       numeric     NULL,
  v_text      text        NULL,
  v_bool      boolean     NULL,
  v_json      jsonb       NULL,
  quality     smallint    NOT NULL,
  source_time timestamptz NULL,
  record_id   uuid        NOT NULL,
  UNIQUE (record_id, time)
) /*PARTITION*/;
CREATE INDEX IF NOT EXISTS property_changes_device_path_time ON wp_history.property_changes (device_id, path, time DESC);

-- Policy overrides per device or type (spec HIS §6). A node reads them from wp_historyconfig, where configuration publishes them.
CREATE TABLE IF NOT EXISTS wp_history.policy_overrides (
  scope  text  NOT NULL,
  key    text  NOT NULL,
  path   text  NOT NULL,
  policy jsonb NOT NULL,
  PRIMARY KEY (scope, key, path)
);

-- Retention overrides per category (spec HIS §8); read from wp_historyconfig too. A missing category uses the spec default.
CREATE TABLE IF NOT EXISTS wp_history.settings (
  category       text NOT NULL,
  retention_days int  NOT NULL,
  PRIMARY KEY (category)
);

-- The privacy purge (spec HIS §12). Personal fields ever declared or seen, per event kind.
CREATE TABLE IF NOT EXISTS wp_history.personal_fields (
  kind  text NOT NULL,
  field text NOT NULL,
  PRIMARY KEY (kind, field)
);

-- The UTC days that are purged.
CREATE TABLE IF NOT EXISTS wp_history.purged_days (
  table_name text        NOT NULL,
  day        date        NOT NULL,
  rows       bigint      NOT NULL,
  purged_at  timestamptz NOT NULL,
  PRIMARY KEY (table_name, day)
);

-- Days that got rows more than a day late, written with the rows: such a day is purged again. No lock between writers and the purge.
CREATE TABLE IF NOT EXISTS wp_history.late_days (
  id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  table_name text   NOT NULL,
  day        date   NOT NULL
);

-- The archive (spec HIS §11). A sealed day gets no rows any more: the writers put them into waiting_<table>. A dropped day stays sealed.
CREATE TABLE IF NOT EXISTS wp_history.archived_days (
  table_name text        NOT NULL,
  day        date        NOT NULL,
  sealed_at  timestamptz NOT NULL,
  rows       bigint      NULL,
  dropped_at timestamptz NULL,
  PRIMARY KEY (table_name, day)
);

CREATE TABLE IF NOT EXISTS wp_history.archived_files (
  table_name text        NOT NULL,
  day        date        NOT NULL,
  number     int         NOT NULL,
  path       text        NOT NULL,
  rows       bigint      NOT NULL,
  bytes      bigint      NOT NULL,
  sha256     text        NOT NULL,
  written_at timestamptz NOT NULL,
  PRIMARY KEY (table_name, day, number)
);

-- The identity of the archive folder; one row.
CREATE TABLE IF NOT EXISTS wp_history.archive_target (
  only_one boolean PRIMARY KEY DEFAULT true CHECK (only_one),
  id       uuid    NOT NULL
);

-- The nodes that are set to archive. While there is one, no node drops rows without a file.
CREATE TABLE IF NOT EXISTS wp_history.archive_nodes (
  node    uuid        PRIMARY KEY,
  seen_at timestamptz NOT NULL
);

-- archive_state: 0 as written, 1 being cleaned of personal data, 2 ready for the archive.
CREATE TABLE IF NOT EXISTS wp_history.waiting_events (LIKE wp_history.events INCLUDING DEFAULTS, archive_state smallint NOT NULL DEFAULT 0, UNIQUE (id, time));
CREATE TABLE IF NOT EXISTS wp_history.waiting_alarms (LIKE wp_history.alarms INCLUDING DEFAULTS, archive_state smallint NOT NULL DEFAULT 0, UNIQUE (id, time));
CREATE TABLE IF NOT EXISTS wp_history.waiting_alarm_timeline (LIKE wp_history.alarm_timeline INCLUDING DEFAULTS, archive_state smallint NOT NULL DEFAULT 0, UNIQUE (record_id, time));
CREATE TABLE IF NOT EXISTS wp_history.waiting_commands (LIKE wp_history.commands INCLUDING DEFAULTS, archive_state smallint NOT NULL DEFAULT 0, UNIQUE (id, time));
CREATE TABLE IF NOT EXISTS wp_history.waiting_property_changes (LIKE wp_history.property_changes INCLUDING DEFAULTS, archive_state smallint NOT NULL DEFAULT 0, UNIQUE (record_id, time));

-- Which generation of the event log a row's newest record is of (#511, PIP §5.6). Added only where it is missing: a column with a constant
-- default is added without rewriting a row or a compressed chunk, and looking first takes no lock on a table that has it.
DO $$
DECLARE missing text;
BEGIN
  FOREACH missing IN ARRAY ARRAY['alarms', 'commands', 'waiting_alarms', 'waiting_commands'] LOOP
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'wp_history' AND table_name = missing AND column_name = 'generation') THEN
      EXECUTE format('ALTER TABLE wp_history.%I ADD COLUMN generation int NOT NULL DEFAULT 0', missing);
    END IF;
  END LOOP;
END $$;

-- The times in which a value was not known (spec HIS §5.1). path: '' the whole device or server, not reachable; '#disabled' the same, disabled;
-- '#moved' the time before the device came to its server; else a property. The entity 00000000-… stands for everything: no node recorded.
CREATE TABLE IF NOT EXISTS wp_history.value_gaps (
  entity_id uuid        NOT NULL,
  path      text        NOT NULL,
  started   timestamptz NOT NULL,
  ended     timestamptz NULL,      -- null while it lasts
  PRIMARY KEY (entity_id, path, started)
);
CREATE UNIQUE INDEX IF NOT EXISTS value_gaps_open ON wp_history.value_gaps (entity_id, path) WHERE ended IS NULL;

-- One row: up to when history has recorded, when a node last ran, and the place in the event log up to which value_gaps is made.
CREATE TABLE IF NOT EXISTS wp_history.recorded (
  only_one   boolean     PRIMARY KEY DEFAULT true CHECK (only_one),
  seen       timestamptz NOT NULL,
  alive      timestamptz NOT NULL,
  generation int         NOT NULL DEFAULT 0,
  seq        bigint      NOT NULL DEFAULT 0
);

-- Where a device belongs (its servers and connection, as one id); home is null for a deleted one.
CREATE TABLE IF NOT EXISTS wp_history.device_homes (
  device_id uuid        PRIMARY KEY,
  home      uuid        NULL,
  changed   timestamptz NOT NULL
);
