-- Views for BI tools on the configuration store (spec RPT §7.1). The columns are a contract: add at the end only, else make v2_ views.
CREATE OR REPLACE VIEW wp_bi.v1_devices WITH (security_barrier) AS
SELECT d.id, coalesce(d.display_name, d.vendor_name) AS name, d.type_id, d.server_id, coalesce(s.display_name, s.vendor_name) AS server_name,
       d.parent_id, d.location_id, d.enabled, d.maintenance, d.orphaned, d.created_at
FROM wp_registry.devices d
LEFT JOIN wp_registry.servers s ON s.id = d.server_id;

CREATE OR REPLACE VIEW wp_bi.v1_locations WITH (security_barrier) AS
SELECT l.id, l.parent_id, l.name_default AS name, l.kind, l.depth
FROM wp_registry.locations l;
