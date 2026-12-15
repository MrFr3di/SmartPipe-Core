# SmartPipe 2.3.0 implementation status

Checked 12 December 2026. The integration branch at
`dc00a87797c0dbb4e286e7086f37c9ce86ff5b81` includes PRs #192 through #210.
The comparison commit on `main` is `693b04e5f2a7e63344eaa092b29c398478cf41e7`.

CI, CodeQL and Documentation passed on that integration commit. The
historical manual CI run `47990024853` was recorded as passing Linux and
Windows package validation and PostgreSQL integration on versions 17.11 and
18.6. The original run is no longer retrievable (HTTP 404 verified on
15 December 2026); the historical result has not been reverified from its
original logs. See [candidate validation](release-acceptance.md).

The final review added breaker, tracing, logging and TTL fixes after #210.
The local Linux validation passed 3,745 tests with PostgreSQL 18.6. All
20 local 2.3.0-rc.2 package pairs passed package checks. The dated changelog
is the source for the stable release notes. The hosted release workflow
validates the final main commit separately.

The published NuGet packages and archived symbols are verified and accepted as
the comparator. The original 2.2.1 producer artifact is unavailable. The
published baseline evidence records which provenance checks are possible.
[Baseline decision and hashes](published-2.2.1-baseline.md)
