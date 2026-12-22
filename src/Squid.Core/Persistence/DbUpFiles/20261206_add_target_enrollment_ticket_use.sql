-- The target enrollment tickets that registrations took: one row per ticket, taken (machine_id NULL) while its first registration runs and
-- completed with the machine it enrolled. The primary key makes taking atomic across pods; a take that never completed (its server stopped)
-- may be taken again once it is older than the take lease. A completed row stays for good: it is how the target the ticket enrolled may present
-- it again when it registers on a restart, and how any other use of it is refused. revoked_date ends every further use (a ticket revoked
-- before it was used gets its row then). No foreign keys: deleting a machine, a user or a space must never be blocked by, or cascade into,
-- these rows (a deleted machine is simply never matched).
CREATE TABLE IF NOT EXISTS target_enrollment_ticket_use (
    ticket_id       varchar(64)  PRIMARY KEY,
    space_id        integer      NOT NULL,
    user_id         integer      NOT NULL,
    machine_id      integer      NULL,
    created_date    timestamptz  NOT NULL DEFAULT now(),
    completed_date  timestamptz  NULL,
    revoked_date    timestamptz  NULL,
    revoked_by      integer      NULL
);
