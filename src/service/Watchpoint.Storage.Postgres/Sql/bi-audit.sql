-- View for BI tools on the audit store (spec RPT §7.1): what was done and when, never by whom or to what. The columns are a contract, as in the other two.
CREATE OR REPLACE VIEW wp_bi.v1_audit WITH (security_barrier) AS
SELECT r.id, r.occurred_at, r.action, (ARRAY['success', 'failure', 'denied'])[r.outcome + 1] AS outcome,
       (ARRAY['normal', 'sensitive', 'critical'])[r.severity + 1] AS severity
FROM wp_audit.records r;
