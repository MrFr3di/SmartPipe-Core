# SmartPipe 2.4.0 release record

Published on 2026-12-31 UTC. The immutable [GitHub release](https://github.com/MrFr3di/SmartPipe-Core/releases/tag/v2.4.0)
and tag `v2.4.0` identify commit `174b1d26e8f3e64d15950ca1bb2d4b895eaf062f`.
All 20 packages target .NET 10. The [compatibility review](../../reference/compatibility/2.3.1-to-2.4.0.md)
uses the published 2.3.1 packages as the previous stable baseline.

## Validation and publication

[PR #236](https://github.com/MrFr3di/SmartPipe-Core/pull/236) passed
[RC14 validation](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53021614120).
The accepted main commit passed [CI](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53026327481),
[CodeQL](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53026327472),
[documentation](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53026327573)
and the [dry run](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53028468732).

The [publishing run](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/53052868295)
succeeded on its first attempt. The [receipt](../../../evidence/2.4.0/index.json)
identifies the three original Actions archives from that run.

| Consumer reports | Count | Artifact ID |
| --- | ---: | --- |
| Linux producer | 81 | 18367136210 |
| Windows replay | 81 | 18366637972 |
| PostgreSQL replay | 8 | 18366207429 |

Both replay jobs verified the same 40 package archives. All 42 GitHub assets
matched the producer byte for byte, including `SHA256SUMS` and `RELEASE_NOTES.md`.
The 20 NuGet packages passed the repository's payload comparison, which excludes
the signature entry. A separate `dotnet nuget verify --all` check verified
all 20 repository signatures. The publishing workflow also checked all 20 symbol packages.

Run `python3 eng/tests/workflow_contract_tests.py` from the repository root
to check the archived ZIP digests and release assets offline. For a fresh
comparison with GitHub and NuGet, follow the [evidence handoff](../2.3.1/evidence.md#handoff-for-future-releases)
with version `2.4.0` and run `53052868295`.
