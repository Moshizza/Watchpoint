-- The revision of every part of the configuration that the nodes keep in memory (spec STO 7.4). Idempotent.
CREATE SCHEMA IF NOT EXISTS wp_config;

CREATE TABLE IF NOT EXISTS wp_config.module_revisions (
    module           text   NOT NULL PRIMARY KEY,
    revision         bigint NOT NULL,
    -- The last transaction that raised it, and the revision before that transaction: what a publish compares.
    written_by       xid8,
    revision_before  bigint NOT NULL
);

-- BEFORE each statement: the row of the part is locked before any row of its tables, always in this order.
CREATE OR REPLACE FUNCTION wp_config.raise_module_revision() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE wp_config.module_revisions
       SET revision_before = CASE WHEN written_by = pg_current_xact_id() THEN revision_before ELSE revision END,
           written_by = pg_current_xact_id(),
           revision = revision + 1
     WHERE module = TG_ARGV[0];
    RETURN NULL;
END $$;
