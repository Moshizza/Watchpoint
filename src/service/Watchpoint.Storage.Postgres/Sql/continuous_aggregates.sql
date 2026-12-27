-- The fallback aggregate tables (spec HIS §10), used when TimescaleDB is not installed: AggregatesManager fills them
-- incrementally, watermark per aggregate. With TimescaleDB these are continuous aggregates instead (created in C#, not here),
-- with the same columns, so query routing (HistoryAggregates) reads either one the same way.
CREATE TABLE IF NOT EXISTS wp_history.events_hourly (
  bucket      timestamptz NOT NULL,
  location_id uuid        NULL,
  kind        text        NOT NULL,
  severity    smallint    NOT NULL,
  count       bigint      NOT NULL,
  UNIQUE NULLS NOT DISTINCT (bucket, location_id, kind, severity)
);

CREATE TABLE IF NOT EXISTS wp_history.alarms_daily (
  bucket                    timestamptz      NOT NULL,
  location_id               uuid             NULL,
  rule_key                  text             NOT NULL,
  priority_final            int              NOT NULL,
  raised_count              bigint           NOT NULL,
  acknowledged_count        bigint           NOT NULL,
  avg_time_to_ack_seconds   double precision NULL,
  max_time_to_ack_seconds   double precision NULL,
  avg_time_to_close_seconds double precision NULL,
  false_alarm_count         bigint           NOT NULL,
  UNIQUE NULLS NOT DISTINCT (bucket, location_id, rule_key, priority_final)
);

CREATE TABLE IF NOT EXISTS wp_history.property_hourly (
  bucket    timestamptz NOT NULL,
  device_id uuid        NOT NULL,
  path      text        NOT NULL,
  min       numeric     NULL,
  avg       numeric     NULL,
  max       numeric     NULL,
  last      numeric     NULL,
  count     bigint      NOT NULL,
  PRIMARY KEY (bucket, device_id, path)
);
CREATE INDEX IF NOT EXISTS property_hourly_series ON wp_history.property_hourly (device_id, path, bucket DESC);

-- The watermark of each fallback job (spec HIS §10): the start of the next window still to compute.
CREATE TABLE IF NOT EXISTS wp_history.aggregate_watermarks (
  name      text        NOT NULL,
  watermark timestamptz NOT NULL,
  PRIMARY KEY (name)
);
