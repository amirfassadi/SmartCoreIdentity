BEGIN;
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'smartcore_identity_runtime') THEN
        EXECUTE 'REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON preview_reviewers, preview_reviewer_audit, schema_versions FROM smartcore_identity_runtime';
        EXECUTE 'GRANT SELECT ON preview_reviewers, preview_reviewer_audit, schema_versions TO smartcore_identity_runtime';
    END IF;
END $$;
INSERT INTO schema_versions(version) VALUES(16);
COMMIT;
