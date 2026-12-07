BEGIN;

ALTER TABLE verification_sessions
    ADD COLUMN referral_token_digest bytea
        CHECK (referral_token_digest IS NULL OR octet_length(referral_token_digest) = 32),
    ADD COLUMN sealed_growth_referral_token bytea,
    ADD CONSTRAINT verification_referral_token_pair CHECK (
        (referral_token_digest IS NULL) = (sealed_growth_referral_token IS NULL)
    );

CREATE TABLE identity_growth_referral_outbox (
    event_id uuid PRIMARY KEY,
    registration_id uuid NOT NULL REFERENCES registrations(id),
    person_id uuid NOT NULL REFERENCES persons(id),
    platform_id uuid NOT NULL,
    token_digest bytea NOT NULL CHECK (octet_length(token_digest) = 32),
    sealed_token bytea,
    accepted_at timestamptz NOT NULL,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    lease_until timestamptz,
    delivered_at timestamptz,
    recovery_needed boolean NOT NULL DEFAULT false,
    last_error text CHECK (last_error IS NULL OR last_error IN (
        'NetworkError', 'Http408', 'Http425', 'Http429', 'Http5xx', 'HttpPermanent'
    )),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (person_id, token_digest),
    CHECK (delivered_at IS NULL OR sealed_token IS NULL)
);

CREATE INDEX identity_growth_referral_outbox_due
    ON identity_growth_referral_outbox (next_attempt_at, event_id)
    WHERE delivered_at IS NULL AND NOT recovery_needed;

INSERT INTO schema_versions(version) VALUES(13);

COMMIT;
