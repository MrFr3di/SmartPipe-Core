# Maintainer documentation

For application development, use the [product guides](../index.md).
For a dependency or behavior change, start with the current contracts below.
Historical records describe the revision that was checked.

## Stable maintainer entry points

| Task | Reference |
| --- | --- |
| Build, test and review a change | [Contribution policy](../../CONTRIBUTING.md) · [Validation commands](../contributing.md) |
| Change a package or dependency | [Package authoring](../contributing/package-authoring.md) · [Package infrastructure](../architecture/package-infrastructure.md) |
| Check a design or ownership decision | [Architecture decisions](../adr/README.md) · [Type ownership](../package-ownership.md) |
| Document an upgrade | [Compatibility and migration table](../reference/compatibility/README.md) · [Changelog](../../CHANGELOG.md) |
| Verify release requirements | [Versioning and compatibility](../../VERSIONING.md) · [Evidence handoff](2.3.1/evidence.md#handoff-for-future-releases) |

## Release archive

| Version | Review | Evidence |
| --- | --- | --- |
| 2.4.0 | [Release status](2.4.0/CURRENT_STATE.md) · [Compatibility](../reference/compatibility/2.3.1-to-2.4.0.md) | [Publication receipt](../../evidence/2.4.0/index.json) · [Publishing run](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53052868295) |
| 2.3.1 | [Release status](2.3.1/CURRENT_STATE.md) · [Contract audit](2.3.1/contract-audit.md) | [Publication receipt](../../evidence/2.3.1/index.json) · [System validation](2.3.1/system-validation.md) |
| 2.3.0 | [Integration history](2.3.0/CURRENT_STATE.md) · [Candidate validation](2.3.0/release-acceptance.md) | [Preserved release evidence](2.3.1/evidence.md#230-receipt) |
| 2.2.1 | [Runtime review](2.2.1/runtime-review-2026-10-08.md) | [Release readiness](2.2.1/release-readiness-2026-10-12.md) |
| 2.2.0 | [Branch and review policy](governance/2.2.0-branch-and-review-policy.md) | [Release archive](2.2.0/README.md) |

Earlier [implementation plans](../superpowers/plans/) and
[design specifications](../superpowers/specs/) remain in the repository.
The product site excludes these working documents from navigation and search.

## Evidence policy

When product behavior changes, update the current documentation and
machine-readable contracts together. Link evidence to the exact candidate,
CI run and package artifacts it covers. Use the compatibility baselines,
package and ownership manifests, and executable consumers to verify claims.
