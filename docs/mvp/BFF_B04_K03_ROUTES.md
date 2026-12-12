# BFF routes for B04 and K03 (SmartCoreIdentity)

All routes are `POST`, require the opaque browser session, CSRF token and the
configured external origin, exactly like the existing `/bff/business/*` routes.

| Route | Upstream | Feature flag |
| --- | --- | --- |
| `/bff/business/customers/list` | `GET /v1/businesses/{id}/customers` | `Bff:BusinessReadEnabled` |
| `/bff/business/customers/detail` | `GET /v1/businesses/{id}/customers/{personId}` | `Bff:BusinessReadEnabled` |
| `/bff/business/customers/trade-access` | `POST .../customers/{personId}/trade-access` | `Bff:BusinessReadEnabled` |
| `/bff/business/purchase-documents/create` | `POST /v1/businesses/{id}/purchase-documents` | `Bff:CommerceCatalogEnabled` |
| `/bff/business/purchase-documents/list` | `GET /v1/businesses/{id}/purchase-documents` | `Bff:CommerceCatalogEnabled` |
| `/bff/business/purchase-documents/read` | `GET .../purchase-documents/{documentId}` | `Bff:CommerceCatalogEnabled` |

Notes:

- The browser sends only ids, the trade-access action/reason and a
  `requestId` UUID that it generates; the BFF never accepts an actor, role or
  permission decision from the body. `actor` is the admission subject of the
  signed service call, and the owner service re-checks authorization.
- `purchase-documents/create` requires the `Idempotency-Key` header; the BFF
  generates the upstream `requestId` and forwards the same key.
- Responses are validated before they reach the browser: business/person ids
  echo, `tradeAccess.state` in `ACTIVE|SUSPENDED`, document ids, quantity and
  integer amount fields.
- `GET /bff/preview-capabilities` reports `businessCustomerAdminEnabled` and
  `purchaseDocumentsEnabled` so the UI can hide nothing that the server would
  not also refuse.
- Contract: `contracts/bff-browser-customer-admin.openapi.yaml` (request,
  response, session/CSRF/Origin requirements, idempotency and real errors).

## Branch history (2026-12-12)

The revision `a5caccb02a17226cde166a1d5ddb39df385c84c1` on
`review/2026-12-11-bff` was a narrow rebuild. It called
`BffStore.EnsureRuntimeReady(protectedPreview)` while `BffStore` had no such
method, so that commit does not compile, and it dropped the BFF migration
runner `006/007/010`, `BffMigrationAcceptance` and `scripts/bff-business-checks.py`
from its lineage.

`review/2026-12-11-bff-r2` starts from the accepted ACL revision
`1006943a64fcdc0127def03f23291a88d0a918e7` and adds only the six routes above.
The previous ACL/runtime fix therefore stays as accepted: `bff-database/006`,
`007`, `010`, the `BffStore` migration steps and `EnsureRuntimeReady`, and the
protected tables from `database/014`-`016`.

## Verification (2026-12-12)

Build:

```bash
cd repos/SmartCoreIdentity
dotnet build tests/SmartCore.Identity.Tests/SmartCore.Identity.Tests.csproj -c Release -m:1 -p:NuGetAudit=false
# Build succeeded, 0 warnings, 0 errors
```

Real PostgreSQL 18.6 isolated cluster (port 55499, migrator login plus the
restricted `smartcore_identity_runtime` login):

```bash
SMARTCORE_BFF_MIGRATION_DB="Host=127.0.0.1;Port=55499;Database=bff_acceptance2;Username=smartcore_identity_bff_migrator;Password=***" \
SMARTCORE_BFF_RUNTIME_DB="Host=127.0.0.1;Port=55499;Database=bff_acceptance2;Username=smartcore_identity_runtime;Password=***" \
dotnet tests/SmartCore.Identity.Tests/bin/Release/net10.0/SmartCore.Identity.Tests.dll --bff-migration-acceptance
# BFF migration acceptance passed: 27 checks
```

Covered: two consecutive `Migrate()` runs record version 10 exactly once,
`EnsureRuntimeReady` accepts the restricted login, and the runtime role cannot
INSERT/UPDATE/DELETE/TRUNCATE `preview_reviewers`, `preview_reviewer_audit` or
`schema_versions` (each statement refused with 42501) while SELECT still works.

The same acceptance was first run on a second isolated database
(`bff_acceptance`) from the ACL revision before the route delta was applied; it
also passed 27/27.
