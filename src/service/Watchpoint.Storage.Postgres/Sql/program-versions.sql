-- Which version of the program has migrated this database, and which programs run on it now (spec STO 6.3). Idempotent.
CREATE SCHEMA IF NOT EXISTS wp_config;

CREATE TABLE IF NOT EXISTS wp_config.program_version (
    -- One row.
    id           boolean     NOT NULL PRIMARY KEY DEFAULT true CHECK (id),
    version      text        NOT NULL,
    migrated_at  timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS wp_config.running_programs (
    node_id  uuid        NOT NULL PRIMARY KEY,
    name     text        NOT NULL,
    version  text        NOT NULL,
    seen_at  timestamptz NOT NULL
);
