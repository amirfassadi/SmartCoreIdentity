# Identity private VPS acceptance

Status: **prepared, not host-demonstrated**.
Date: 2026-11-06
Current review source: `619c7583f94597a5f662704c981ec5d7ebf69816`
Review branch: `codex/unified-identity-ui`
Draft PR: https://github.com/amirfassadi/SmartCoreIdentity/pull/8

## Current implementation checklist

- [x] Development/Testing-only registration, verified contact and provisioning to Ready.
- [x] Same-origin BFF sign-in, profile, refresh, logout and old-session rejection.
- [x] Recovery enrollment, one-time acknowledgment, contact-plus-recovery password reset and replacement recovery enrollment.
- [x] Password change and account UI in fa/en with RTL/LTR and compact layouts.
- [x] Production startup and public-user delivery remain explicitly disabled.
- [x] Existing private HTTPS/BFF/Identity paths keep diagnostic routes and keys outside Next.js and browser ingress.
- [x] Development inbox delivery is operator-side and makes no SMS/email/voice/provider call.
- [ ] Real VPS inventory/compatibility executed from an authorized operator session.
- [ ] Dedicated VPS database/role provisioned and owned-process application state exercised.
- [ ] Owner browser acceptance through the private SSH tunnel or approved private TLS path.
- [ ] Controlled VPS restart preserved database, key ring and session state.

## Exact CI/source evidence

All following workflow runs were completed successfully for source
`619c7583f94597a5f662704c981ec5d7ebf69816`:

| Workflow | Run |
| --- | --- |
| Browser B1+B2+B3 acceptance | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030368 |
| Registration backend | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030447 |
| Documentary candidate checks | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030171 |
| Local B1+B2+B3 preflight | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030164 |
| Persistent private workspace (no SMS) | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030119 |
| Debian 12 and Ubuntu private VPS bundle | https://github.com/amirfassadi/SmartCoreIdentity/actions/runs/42081030484 |

The private VPS bundle run uploaded artifact `smartcore-identity-private-linux-x64`,
artifact ID `13440317192`, GitHub artifact digest
`sha256:5683520eff3c03a4564cc4b352393ab3e13f3bd036821625d9de40f0e8a3d639`,
and retention expiry 2026-12-05. The artifact is tied to the exact source SHA above.
This is CI evidence only, not proof that any VPS host or database was modified or
accepted. The archive carries no initialized configuration or secrets.

## Host acceptance status

The checked-out branch and origin are synchronized at
`619c7583f94597a5f662704c981ec5d7ebf69816`; the working tree has no pending changes
before this report. No authorized SSH host/profile is configured in this environment:
there is no `~/.ssh/config`, configured SSH alias, and no GitHub Actions artifact
credential available locally. Historical host values in the implementation documents
must not be reused as inventory facts.

Consequently, no read-only inventory, compatibility check, database provisioning,
bundle installation, browser journey or VPS restart was performed. SSH access, host
identity and existing server ownership must be supplied by the operator in an
authorized shell; passwords and private keys are never requested or committed.

## Private host runbook

The successful bundle workflow is the source selected for this work. On an isolated
authorized host, run only the committed read-only inventory first:

```sh
bash deploy/preflight/identity-vps-readonly.sh
```

Do not assume Ubuntu/Debian, PostgreSQL version, user, ports, memory or disk until
that inventory is observed. Build artifacts elsewhere; do not install tools or
replace runtimes on the host. Download the two published files, verify the archive
with the checksum from the trusted run, and use a destination that does not already
exist. See [PRIVATE_VPS_BUNDLE.md](docs/implementation/PRIVATE_VPS_BUNDLE.md).

Do not run `provision-db` or `run` until isolation and target compatibility are
confirmed from inventory. Reject occupied ports rather than killing their owners.
The runner creates only `smartcore_identity_private`, preserves its initialization
ownership marker, uses loopback listeners, refuses public ingress changes and does
not restart PostgreSQL.

Access through:

```sh
ssh -p SSH_PORT -N -L 7443:127.0.0.1:7443 USER@VPS_HOST
```

Use `https://localhost:7443/fa` or `/en`. Use synthetic accounts and the protected
`python3 run.py inbox` operator command. Never expose inbox routes, keys, OTPs,
passwords, tokens or recovery codes to browser/public proxy/logs.

## Required private acceptance sequence

1. Registration with a synthetic `@example.test` contact and Ready transition through the protected inbox.
2. Explicit sign-in and profile retrieval through the actual BFF.
3. BFF refresh evidence, logout, then profile rejection of the old session.
4. Recovery-code enrollment and single one-time acknowledgement.
5. Password reset using the required verified-contact proof and enrolled recovery proof.
6. Sign-in with the new password and replacement recovery enrollment.
7. fa/en, RTL/LTR, loading/error states and 320/390px layouts.
8. Controlled owned-process restart, then preserved database/key/session behavior.
9. Logout/session rejection and safe stop/resume using only owned process groups.

No real delivery is used. Kavenegar and all real SMS/provider activity remain disabled.

## Public production gates still open

- Canonical Platform PR sequencing: Platform PR #11/schema 1.2.2 provenance must
  merge first and be verified against Identity.
- Real production startup/configuration, TLS, secure cookies and secret rotation.
- Real provider-neutral delivery, delivery ambiguity, anti-pumping and spend ceilings.
- Delivered operator alerts and escalation.
- Backup/restore and coordinated key-ring/database recovery.
- Retention and ownership/contact-release policy.
- Load, latency, pool/queue, failover and operational acceptance.
- Iran privacy/terms/retention notices and operator audit workflow.

Private VPS testing proves only a private Development/Testing operating path. It
does not authorize public users, canonical merges or real-user deployment.

## Repository handoff

Documentation commit prepared locally:

- `2684043` — `docs: record private VPS acceptance preparation`

The origin branch was not updated because this environment has no authorized GitHub
credential/credential prompt. The local review branch therefore differs from
origin/PR head until a credentialed push succeeds. PR #8 remains Draft at source
`619c7583f94597a5f662704c981ec5d7ebf69816` and still has no real VPS acceptance result.
