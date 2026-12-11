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
- `GET /bff/preview-capabilities` now reports
  `businessCustomerAdminEnabled` and `purchaseDocumentsEnabled` so the UI can
  hide nothing that the server would not also refuse.

Build check:

```bash
cd repos/SmartCoreIdentity
dotnet build src/SmartCore.Identity.Bff.Host/SmartCore.Identity.Bff.Host.csproj -c Debug
# Build succeeded, 0 warnings, 0 errors
```
