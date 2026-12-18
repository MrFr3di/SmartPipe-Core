# SmartPipe 2.3.0 implementation status

Checked 12 December 2026. The integration branch at
`dc00a87797c0dbb4e286e7086f37c9ce86ff5b81` includes PRs #192 through #210.
The comparison commit on `main` is `693b04e5f2a7e63344eaa092b29c398478cf41e7`.

CI, CodeQL and Documentation passed on that integration commit. The
December 12 review recorded successful Linux and Windows package validation
and PostgreSQL integration on 17.11 and 18.6 in manual CI run `47990024853`.
On December 18 the run page and API returned HTTP 404. See the
[candidate validation procedure](release-acceptance.md) and the separate
[archived evidence for the final 2.3.0 release](../2.3.1/evidence.md).

The final review added breaker, tracing, logging and TTL fixes after #210.
The local Linux validation passed 3,745 tests with PostgreSQL 18.6. All
20 local 2.3.0-rc.2 package pairs passed package checks. The dated changelog
is the source for the stable release notes. The hosted release workflow
validates the final main commit separately.

The published NuGet packages and archived symbols are verified and accepted as
the comparator. The original 2.2.1 producer artifact is unavailable. The
published baseline evidence records which provenance checks are possible.
[Baseline decision and hashes](published-2.2.1-baseline.md)
