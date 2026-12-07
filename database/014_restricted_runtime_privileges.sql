BEGIN;
DO $$
DECLARE
    target_schema name := current_schema();
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'smartcore_identity_runtime') THEN
        EXECUTE format('GRANT USAGE ON SCHEMA %I TO smartcore_identity_runtime', target_schema);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO smartcore_identity_runtime', target_schema);
        EXECUTE format('GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA %I TO smartcore_identity_runtime', target_schema);
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'smartcore_identity_migrator') THEN
            EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE smartcore_identity_migrator IN SCHEMA %I GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO smartcore_identity_runtime', target_schema);
            EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE smartcore_identity_migrator IN SCHEMA %I GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO smartcore_identity_runtime', target_schema);
        END IF;
    END IF;
END $$;
INSERT INTO schema_versions(version) VALUES(14);
COMMIT;
