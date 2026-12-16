-- Forward migration: username support for persons and verification sessions.
BEGIN;
ALTER TABLE persons ADD COLUMN IF NOT EXISTS username text;
CREATE UNIQUE INDEX IF NOT EXISTS persons_username_unique ON persons (lower(username)) WHERE username IS NOT NULL;
ALTER TABLE verification_sessions ADD COLUMN IF NOT EXISTS username text;
INSERT INTO schema_versions(version) VALUES(17) ON CONFLICT DO NOTHING;
COMMIT;
