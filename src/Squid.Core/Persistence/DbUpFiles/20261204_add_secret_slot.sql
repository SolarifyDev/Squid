-- A secret a person enters on a Squid page so it never passes through an AI agent: the agent's plan asks for it, the owner enters it, the plan
-- uses it once, in the one field of the one operation it was asked for (target_*: any change to the operation is another target). A value the server generates for a plan is kept here too, under an id derived
-- from the plan, so a resumed plan uses the same one. The id is otherwise an unguessable random text. The value is stored encrypted, cleared
-- once the plan that used it applied, and purged with the row after it expires. No foreign keys: deleting a user, a key or a space must never
-- be blocked by, or cascade into, these short-lived rows.
CREATE TABLE IF NOT EXISTS secret_slot (
    id                   varchar(64)   PRIMARY KEY,
    space_id             integer       NOT NULL,
    user_id              integer       NOT NULL,
    api_key_id           integer       NOT NULL DEFAULT 0,
    label                varchar(200)  NOT NULL,
    purpose              varchar(1000) NULL,
    state                smallint      NOT NULL,
    encrypted_value      text          NULL,
    created_date         timestamptz   NOT NULL DEFAULT now(),
    expires_at           timestamptz   NOT NULL,
    filled_date          timestamptz   NULL,
    consumed_date        timestamptz   NULL,
    consumed_by_plan_id  varchar(64)   NULL,
    target_message       varchar(200)  NOT NULL,
    target_field         varchar(1000) NOT NULL,
    target_route_values  text          NOT NULL,
    target_body_digest   char(64)      NOT NULL,
    target_description   varchar(1000) NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_secret_slot_expires_at ON secret_slot (expires_at);

CREATE INDEX IF NOT EXISTS ix_secret_slot_consumed_by_plan_id ON secret_slot (consumed_by_plan_id);

CREATE INDEX IF NOT EXISTS ix_secret_slot_user_state ON secret_slot (user_id, state);
