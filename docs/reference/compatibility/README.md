# Compatibility reference

## Version transitions

Find your installed version in the first column. Follow the migration steps
for each transition in order. The matrix lists changes in application behavior
and package ownership. Release notes summarize the changes in the target version.

| From | To | Migration steps | Compatibility matrix | Release notes |
| --- | --- | --- | --- | --- |
| 2.3.1 | 2.4.0 (development) | [Streams, dependencies and cancellation](../../migration/2.4.0-integration-packages.md) | [2.3.1 → 2.4.0](2.3.1-to-2.4.0.md) | [2.4.0](../../releases/2.4.0.md) |
| 2.3.0 | 2.3.1 (stable) | [Servicing update](../../migration/2.3.1-integration-packages.md) | [2.3.0 → 2.3.1](2.3.0-to-2.3.1.md) | [2.3.1](../../releases/2.3.1.md) |
| 2.2.1 | 2.3.0 | [Breaking changes](../../migration/2.3.0-integration-packages.md) | [2.2.1 → 2.3.0](2.2.1-to-2.3.0.md) | [2.3.0](../../releases/2.3.0.md) |
| 2.2.0 | 2.2.1 | [Servicing update](../../migration/2.2.1-integration-packages.md) | [2.2.0 → 2.2.1](2.2.0-to-2.2.1.md) | [2.2.1](../../releases/2.2.1.md) |
| 2.1.2 | 2.2.0 | [Package split](../../migration/2.2.0-integration-packages.md) | [2.1.2 → 2.2.0](2.1.2-to-2.2.0.md) | [2.2.0](../../releases/2.2.0.md) |

## Earlier migrations by component

- [Legacy pipelines to typed pipelines](../../migration/legacy-to-typed.md)
- [JSON package split in 2.1.2](../../migration/2.1.2-json-package-split.md)
- [Core definitions](../../migration/2.2.0-core-definition-model.md) and [CSV package split](../../migration/2.2.0-csv-package-split.md) in 2.2.0
- [Hosting](../../migration/2.2.0-hosting.md) and [health checks](../../migration/2.2.0-health-checks.md) in 2.2.0

See the [versioning rules](../../../VERSIONING.md) for compatibility baselines
and the [support policy](../../../SUPPORT.md) for supported releases.
