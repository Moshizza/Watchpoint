-- Views for BI tools on the history store (spec RPT §7.1). The columns are a contract: add at the end only, else make v2_ views.
-- Never here: personal, person_refs, ids of users, texts that people typed.
CREATE OR REPLACE VIEW wp_bi.v1_alarms WITH (security_barrier) AS
SELECT a.id, a.time AS raised_at, a.rule_id, a.rule_key, (ARRAY['device', 'server'])[a.source_kind + 1] AS source_kind, a.source_id, a.source_name,
       a.location_id, a.type_id, (ARRAY['active', 'acknowledged', 'activeResolved', 'resolved', 'closed', 'shelved'])[a.state + 1] AS state,
       a.priority_initial, a.priority_final AS priority, a.count AS occurrences, a.last_occurrence_at, a.acknowledged_at, a.resolved_at, a.closed_at,
       a.false_alarm, a.escalation_level
FROM wp_history.alarms a;

CREATE OR REPLACE VIEW wp_bi.v1_alarm_timeline WITH (security_barrier) AS
SELECT t.record_id AS id, t.time, t.alarm_id, t.kind
FROM wp_history.alarm_timeline t;

-- The fields of an event as { "name": value }, without those that are personal: the split of HIS §5, and for rows of before a type was known its
-- table personal_fields (HIS §12). The text of a note is not here.
CREATE OR REPLACE VIEW wp_bi.v1_events WITH (security_barrier) AS
SELECT e.id, e.time, e.kind, (ARRAY['device', 'health', 'system', 'operator', 'alarm', 'command'])[e.category + 1] AS category,
       (ARRAY['unknown', 'normal', 'normalActive', 'warning', 'offline', 'fault', 'alarm'])[e.severity + 1] AS severity,
       e.source_time, (ARRAY['device', 'server'])[e.entity_kind + 1] AS source_kind, e.entity_id AS source_id, e.source_name, e.server_id, e.location_id, e.type_id,
       CASE WHEN e.kind <> 'operator.note' THEN coalesce(
         (SELECT jsonb_object_agg(f.key, f.value->'v') FROM jsonb_each(e.payload) f
          WHERE f.key <> ALL (/*REFERENCES*/) AND NOT EXISTS (SELECT 1 FROM wp_history.personal_fields p WHERE p.kind = e.kind AND p.field = f.key)), '{}') END AS fields
FROM wp_history.events e;

CREATE OR REPLACE VIEW wp_bi.v1_commands WITH (security_barrier) AS
SELECT c.id, c.time AS requested_at, c.group_id, c.device_id, c.device_name, c.path AS command, c.issuer->>'type' AS issued_by,
       (ARRAY['normal', 'sensitive', 'critical'])[c.risk + 1] AS risk, (ARRAY['critical', 'high', 'normal', 'background'])[c.priority + 1] AS priority,
       (ARRAY['requested', 'rejected', 'awaitingApproval', 'queued', 'dispatched', 'succeeded', 'failed', 'timedOut', 'expired', 'cancelled', 'verified',
              'unverified'])[c.state + 1] AS state,
       coalesce(c.failure->>'category', c.failure->>'code') AS failure, c.queued_at, c.dispatched_at, c.completed_at, c.verified_at, c.attempt AS attempts
FROM wp_history.commands c;
