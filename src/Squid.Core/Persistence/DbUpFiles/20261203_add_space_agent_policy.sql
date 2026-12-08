-- What AI agents may do in a space. A space without a row, or a null value, uses the server defaults (agents enabled, a Medium change through
-- a plan), so nothing changes until an administrator sets one. No foreign key: a row of a deleted space is inert and never blocks the delete.
CREATE TABLE IF NOT EXISTS space_agent_policy (
    space_id            integer     PRIMARY KEY,
    agent_access        smallint    NULL,
    medium_risk_mode    smallint    NULL,
    created_date        timestamptz NOT NULL DEFAULT now(),
    created_by          integer     NOT NULL,
    last_modified_date  timestamptz NOT NULL DEFAULT now(),
    last_modified_by    integer     NOT NULL
);
