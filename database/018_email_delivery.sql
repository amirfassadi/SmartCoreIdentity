-- Forward migration: email delivery tracking columns.
BEGIN;
ALTER TABLE delivery_outbox ADD COLUMN IF NOT EXISTS delivery_attempts integer NOT NULL DEFAULT 0;
ALTER TABLE delivery_outbox ADD COLUMN IF NOT EXISTS next_delivery_attempt_at timestamptz;
ALTER TABLE delivery_outbox ADD COLUMN IF NOT EXISTS delivery_error text;
ALTER TABLE setup_delivery_outbox ADD COLUMN IF NOT EXISTS delivered_at timestamptz;
ALTER TABLE setup_delivery_outbox ADD COLUMN IF NOT EXISTS delivery_attempts integer NOT NULL DEFAULT 0;
ALTER TABLE setup_delivery_outbox ADD COLUMN IF NOT EXISTS next_delivery_attempt_at timestamptz;
ALTER TABLE setup_delivery_outbox ADD COLUMN IF NOT EXISTS delivery_error text;
INSERT INTO schema_versions(version) VALUES(18) ON CONFLICT DO NOTHING;
COMMIT;
