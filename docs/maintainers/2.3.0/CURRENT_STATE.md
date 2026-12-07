# SmartPipe 2.3.0 implementation status

Checked 7 December 2026. `main` resolves to
`693b04e5f2a7e63344eaa092b29c398478cf41e7`. The integration branch at
`ff669154026028e20a54cb185fadf5245e9ee752` contains the SDK servicing,
CI routing, baseline, logging, allocation, correlation, resilience, migration
and historical format work. Publication and the eventual `main` merge remain
separate decisions.

| Slice | Pull request | Status at this check |
| --- | --- | --- |
| S03 MetadataBag, CI, S00 baseline | #192, #193, #194 | Integrated |
| S11A HTTP allocations, DEP-01 SDK, S13 resilience | #195, #196, #197 | Integrated |
| S11B correlation, S08 Dapper, S09 facade, S01 logging, S10 formats | #198 through #202 | Integrated |
| S14 prerelease tooling, S02 tracing | #203, #204 | Hosted validation |
| S04 output policy, S05 configuration, S06 breaker, S07 elapsed time, S12 metrics | #205 through #209 | Hosted validation with explicit merge order |
| S14 final release candidate | Versioned candidate | Package graph, consumer and immutable artifact validation |

The published NuGet packages and archived symbols are verified and accepted as
the comparator. The original 2.2.1 producer artifact is unavailable. The
published baseline evidence records which provenance checks are possible.
[Baseline decision and hashes](published-2.2.1-baseline.md)
