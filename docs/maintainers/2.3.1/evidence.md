# Release evidence and retention

## 2.3.0 receipt

Workflow `299600613`, run `48983221729`,
attempt 1, succeeded on main at `10f86e3b79479b96e381ab29b8ec10346ac64fbd`.
The Git tag resolves to this commit. The Actions run returned HTTP 404 on
2026-12-19. All three archived ZIPs still passed SHA-256 and CRC checks.
Original ZIPs were retrieved on
2026-12-13 at 07:51:20 UTC. The [archive index](../../../evidence/2.3.0/index.json)
records artifact digests, creation times, job IDs, all release asset SHA-256
values and the separate NuGet archive hashes. ZIP filenames are artifact IDs.

| Archive | Job | Verification |
|---|---|---|
| [Producer](../../../evidence/2.3.0/16620638226.zip) | 150660834167 | 63 passed reports |
| [Windows](../../../evidence/2.3.0/16621736636.zip) | 150664478985 | 63 passed reports |
| [PostgreSQL](../../../evidence/2.3.0/16620064594.zip) | 150664478954 | 7 passed reports |

All three original ZIP hashes match GitHub Actions. The immutable
[release](https://github.com/MrFr3di/SmartPipe-Core/releases/tag/v2.3.0)
has 42 assets. Each downloaded file matches its GitHub digest and its
producer entry byte for byte. The 20 nupkg and 20 snupkg hashes also match
the producer manifest and SHA256SUMS. RELEASE_NOTES.md and SHA256SUMS
are the other two assets. Nothing was added to the release.

For each of the 20 IDs in the manifest the NuGet flat-container nupkg
matched the producer payload through `eng/compare-nuget-package-payload.ps1`.
The contract compares entry names, lengths and SHA-256, excluding the
repository signature. This is payload equivalence, not signature validation.
Published archive hashes are recorded independently. The 20 restored
comparator archives in the local NuGet cache matched those hashes. Symbols are verified
at producer and release level only.

## Handoff for future releases

The release maintainer captures evidence immediately after publication,
within 24 hours and before advancing the comparator. Keep the original ZIPs
and index indefinitely in a separate versioned directory under `evidence/`
through a reviewed change. Include this directory in repository backups.
Add the new version to the offline archive checks in
`eng/tests/workflow_contract_tests.py`. These recompute each ZIP digest
and check the release assets inside the producer against the reviewed index.
Do not depend on Actions retention or attach files to an immutable release.
Review reports for private data before sharing. If an archive cannot be
published, retain the original in restricted durable storage and record its
location and digest. Never replace a missing original with a repacked ZIP.

From a checkout with the published tag, use GitHub CLI, curl, Python 3 and
PowerShell 7. Select the successful publishing run, never the dry run.
The following example uses a fresh staging directory. Preserve the actual
retrieval timestamp when replaying existing archives.

```bash
set -euo pipefail
version=2.3.0
run=48983221729
repo=MrFr3di/SmartPipe-Core
dir=$(mktemp -d)
archive="$dir/archive"
mkdir -p "$archive" "$dir/release" "$dir/nuget"
for endpoint in "releases/tags/v$version" "actions/runs/$run"{,/jobs,/artifacts}; do
  gh api "repos/$repo/$endpoint" > "$dir/${endpoint##*/}.json"
done
for id in $(jq -r '.artifacts[].id' "$dir/artifacts.json"); do
  gh api "repos/$repo/actions/artifacts/$id/zip" > "$archive/$id.zip"
done
received=$(date -u +%FT%TZ)
gh release download "v$version" --repo "$repo" -D "$dir/release"
for file in "$dir/release/"*.nupkg; do
  name=${file##*/}
  id=${name%.$version.nupkg}
  curl -fsSL --retry 3 "https://api.nuget.org/v3-flatcontainer/${id,,}/$version/${name,,}" -o "$dir/nuget/$name"
done
python3 eng/verify-release-evidence.py "$version" "$run" "$dir" "$archive" "$received" > "$dir/index.json"
mv "$dir/index.json" "$archive/"
```

This Bash example also requires jq. Copy the verified archive directory to
a new `evidence/<version>/` only after all checks pass. Never overwrite an
accepted receipt. A missing artifact, unexpected job or asset, recovery run
with mixed attempts, failed payload comparison or changed package graph
requires review and blocks automatic baseline acceptance. Record exceptions
and their scope explicitly. Do not rebuild a published version.
