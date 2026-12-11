# Ludarium documentation

Start with the [project README](../README.md) for what Ludarium does and how to run it. This folder
holds the reference material behind it.

## Running Ludarium

| Document | What it covers |
| --- | --- |
| [Deployment guide](../deploy/README.md) | Docker Compose and Unraid installation, configuration, backups, upgrades and player sidecars |
| [Release and rollback](../deploy/PROJECT_RELEASE.md) | Rehearsing a release in isolation, promoting the same image and rolling back |
| [Security policy](../SECURITY.md) | Supported versions and how to report a vulnerability |
| [Licensing](licensing.md) | First-party licence and the status of third-party components |

## Principles

- [Safety invariants](safety-invariants.md): the rules every release keeps, referenced by number in
  code and decision records.
- [Architecture decision records](adr/): one file per decision, numbered in the order they were made.

## Design reference

The [`design`](design/) folder describes the product and its architecture.

| Area | Documents |
| --- | --- |
| Product | [Overview](design/overview.md) · [Requirements](design/product-requirements.md) · [Scope and non-goals](design/scope-and-non-goals.md) · [Acceptance criteria](design/acceptance-criteria.md) |
| Architecture | [System architecture](design/architecture.md) · [Domain model](design/domain-model.md) · [Data model](design/data-model.md) · [Background jobs](design/background-jobs.md) · [API contract](design/api-contract.md) |
| Cataloguing | [Scan engine](design/scan-engine.md) · [ROM identification](design/rom-identification.md) · [Windows package analysis](design/windows-package-analysis.md) · [Bundles and relationships](design/bundles-and-relationships.md) · [Matching, deduplication and review](design/matching-dedup-review.md) · [Library health and integrity](design/library-health-integrity.md) |
| Operations | [Unraid deployment model](design/unraid-deployment.md) · [Security and privacy threat model](design/security-threat-model.md) · [Observability and audit](design/observability-audit.md) · [Test strategy](design/test-strategy.md) |
| Interface | [Information architecture](design/ux-information-architecture.md) · [Design system](design/design-system.md) · [Page specifications](design/page-specs.md) · [Motion and experience](design/motion-and-experience.md) · [Accessibility and responsive layout](design/accessibility-responsive.md) |
| Brand | [Naming and brand](brand/naming-and-brand.md) · [Interface copy guide](brand/ux-copy-guide.md) |

The design documents describe intent. Where they and the code disagree, the code, its tests and the
newest decision record are authoritative.
