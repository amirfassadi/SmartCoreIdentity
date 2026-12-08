BEGIN;
-- Version 7 exists in two lineages: this branch's 007_protected_runtime_privileges.sql
-- and the preview lineage's 007_protected_preview_runtime.sql. Because the runner is
-- gated on version presence, a database that took the other 007 never applies the
-- protected-table restriction. Version 10 is free in both lineages, re-applies the
-- restriction idempotently and verifies the result before recording itself.
DO $$
DECLARE
    target_schema name := current_schema();
    protected_table text;
    qualified text;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'smartcore_identity_runtime') THEN
        RAISE EXCEPTION 'Identity runtime role is required for BFF migrations';
    END IF;
    IF to_regclass(format('%I.preview_reviewers', target_schema)) IS NULL
        OR to_regclass(format('%I.preview_reviewer_audit', target_schema)) IS NULL
        OR to_regclass(format('%I.schema_versions', target_schema)) IS NULL THEN
        RAISE EXCEPTION 'Identity protected tables must be migrated before BFF runtime restrictions';
    END IF;
    FOREACH protected_table IN ARRAY ARRAY['preview_reviewers', 'preview_reviewer_audit', 'schema_versions']
    LOOP
        qualified := format('%I.%I', target_schema, protected_table);
        EXECUTE format('REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON TABLE %s FROM smartcore_identity_runtime', qualified);
        EXECUTE format('GRANT SELECT ON TABLE %s TO smartcore_identity_runtime', qualified);
        IF has_table_privilege('smartcore_identity_runtime', qualified, 'INSERT')
           OR has_table_privilege('smartcore_identity_runtime', qualified, 'UPDATE')
           OR has_table_privilege('smartcore_identity_runtime', qualified, 'DELETE')
           OR has_table_privilege('smartcore_identity_runtime', qualified, 'TRUNCATE') THEN
            RAISE EXCEPTION 'Runtime role still mutates protected table %', qualified;
        END IF;
        IF NOT has_table_privilege('smartcore_identity_runtime', qualified, 'SELECT') THEN
            RAISE EXCEPTION 'Runtime role lost SELECT on protected table %', qualified;
        END IF;
    END LOOP;
END $$;
INSERT INTO bff_schema_versions(version) VALUES(10);
COMMIT;
