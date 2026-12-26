-- State store tables (spec STO §7.3). Idempotent; run by the provider bootstrap, not by EF migrations.
CREATE SCHEMA IF NOT EXISTS wp_state;

CREATE TABLE IF NOT EXISTS wp_state.items (
  kind        text        NOT NULL,
  key         uuid        NOT NULL,
  partition   smallint    NOT NULL,
  payload     jsonb       NOT NULL,
  sequence    bigint      NOT NULL,
  updated_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (kind, key)
);
CREATE INDEX IF NOT EXISTS items_kind_partition ON wp_state.items (kind, partition);

CREATE TABLE IF NOT EXISTS wp_state.checkpoints (
  consumer    text        NOT NULL,
  partition   smallint    NOT NULL,
  sequence    bigint      NOT NULL,
  written_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (consumer, partition)
);

-- Which event-log stream a checkpoint belongs to (#469). NULL: written by an older version.
ALTER TABLE wp_state.checkpoints ADD COLUMN IF NOT EXISTS stream bigint;

-- The streams of the event log as last seen (spec PIP §5.6, #511).
CREATE TABLE IF NOT EXISTS wp_state.log_streams (
  stream               text        NOT NULL PRIMARY KEY,
  generation           int         NOT NULL,
  created              bigint      NOT NULL,
  sequence             bigint      NOT NULL,
  record_id            text,
  record_time          timestamptz,
  replaced_at          timestamptz,
  newest_had           timestamptz,
  newest_now           timestamptz,
  acknowledged_at      timestamptz,
  acknowledged_by      text,
  recreate_claim_until timestamptz
);
-- From which sequence of the new stream followers go on after a replacement (PIP §5.6).
ALTER TABLE wp_state.log_streams ADD COLUMN IF NOT EXISTS resume_from bigint;
-- The creation time positions were stored with, for a stream that moved to the store of a cluster (CLU §4.3).
ALTER TABLE wp_state.log_streams ADD COLUMN IF NOT EXISTS known_as bigint;
