BEGIN;
CREATE TABLE preview_reviewers (
 reviewer_code text PRIMARY KEY CHECK(reviewer_code ~ '^reviewer-[0-9]{2}$'),
 person_id uuid NOT NULL UNIQUE REFERENCES persons(id),
 enabled boolean NOT NULL,
 provisioned_at timestamptz NOT NULL,
 provisioned_by text NOT NULL CHECK(length(provisioned_by) BETWEEN 1 AND 160),
 disabled_at timestamptz,
 disabled_by text CHECK(disabled_by IS NULL OR length(disabled_by) BETWEEN 1 AND 160),
 CHECK((enabled AND disabled_at IS NULL AND disabled_by IS NULL)
    OR (NOT enabled AND disabled_at IS NOT NULL AND disabled_by IS NOT NULL))
);
CREATE TABLE preview_reviewer_audit (
 id uuid PRIMARY KEY,
 reviewer_code text NOT NULL REFERENCES preview_reviewers(reviewer_code),
 person_id uuid NOT NULL REFERENCES persons(id),
 action text NOT NULL CHECK(action IN ('Provisioned','ProvisionNoOp','Disabled','DisableNoOp')),
 operator_identity text NOT NULL CHECK(length(operator_identity) BETWEEN 1 AND 160),
 credential_file_name text CHECK(credential_file_name IS NULL
   OR credential_file_name ~ '^reviewer-[0-9]{2}-[0-9a-f]{32}\.json$'),
 occurred_at timestamptz NOT NULL
);
CREATE FUNCTION preview_reviewer_audit_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 RAISE EXCEPTION 'Preview reviewer audit is append-only' USING ERRCODE='23514';
END $$;
CREATE TRIGGER preview_reviewer_audit_no_update
 BEFORE UPDATE OR DELETE ON preview_reviewer_audit
 FOR EACH ROW EXECUTE FUNCTION preview_reviewer_audit_immutable();
CREATE FUNCTION preview_reviewer_disable_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='DELETE'
   OR (NEW.reviewer_code,NEW.person_id,NEW.provisioned_at,NEW.provisioned_by)
      IS DISTINCT FROM (OLD.reviewer_code,OLD.person_id,OLD.provisioned_at,OLD.provisioned_by)
   OR NOT OLD.enabled OR NEW.enabled OR NEW.disabled_at IS NULL OR NEW.disabled_by IS NULL THEN
  RAISE EXCEPTION 'Preview reviewers may only be disabled' USING ERRCODE='23514';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER preview_reviewer_disable_only
 BEFORE UPDATE OR DELETE ON preview_reviewers
 FOR EACH ROW EXECUTE FUNCTION preview_reviewer_disable_only();

DO $$
BEGIN
 IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='smartcore_identity_runtime') THEN
  EXECUTE 'GRANT SELECT ON preview_reviewers, preview_reviewer_audit TO smartcore_identity_runtime';
  EXECUTE 'REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON preview_reviewers, preview_reviewer_audit FROM smartcore_identity_runtime';
   EXECUTE 'GRANT SELECT ON schema_versions TO smartcore_identity_runtime';
   EXECUTE 'REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON schema_versions FROM smartcore_identity_runtime';
 END IF;
END $$;
INSERT INTO schema_versions(version) VALUES(15);
COMMIT;
