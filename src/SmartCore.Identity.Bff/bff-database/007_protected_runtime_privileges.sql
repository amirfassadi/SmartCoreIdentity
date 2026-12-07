BEGIN;
DO $$
DECLARE
    target_schema name := current_schema();
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'smartcore_identity_runtime') THEN
        RAISE EXCEPTION 'Identity runtime role is required for BFF migrations';
    END IF;
    IF to_regclass(format('%I.preview_reviewers', target_schema)) IS NULL
        OR to_regclass(format('%I.preview_reviewer_audit', target_schema)) IS NULL
        OR to_regclass(format('%I.schema_versions', target_schema)) IS NULL THEN
        RAISE EXCEPTION 'Identity protected tables must be migrated before BFF runtime restrictions';
    END IF;
    EXECUTE format(
        'REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON TABLE %I.preview_reviewers, %I.preview_reviewer_audit, %I.schema_versions FROM smartcore_identity_runtime',
        target_schema, target_schema, target_schema);
    EXECUTE format(
        'GRANT SELECT ON TABLE %I.preview_reviewers, %I.preview_reviewer_audit, %I.schema_versions TO smartcore_identity_runtime',
        target_schema, target_schema, target_schema);
END $$;
INSERT INTO bff_schema_versions(version) VALUES(7);
COMMIT;
