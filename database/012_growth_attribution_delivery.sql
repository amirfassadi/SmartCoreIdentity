BEGIN;

CREATE TABLE identity_growth_attribution_outbox (
    event_id uuid PRIMARY KEY REFERENCES event_outbox(id),
    payload jsonb NOT NULL,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    lease_until timestamptz,
    delivered_at timestamptz,
    recovery_needed boolean NOT NULL DEFAULT false,
    last_error text CHECK (last_error IS NULL OR last_error IN (
        'NetworkError', 'Http408', 'Http425', 'Http429', 'Http5xx', 'HttpPermanent'
    ))
);

CREATE INDEX identity_growth_attribution_outbox_due
    ON identity_growth_attribution_outbox (next_attempt_at, event_id)
    WHERE delivered_at IS NULL AND NOT recovery_needed;

INSERT INTO schema_versions(version) VALUES(12);

COMMIT;
