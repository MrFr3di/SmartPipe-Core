# S03 MetadataBag allocation evidence

`MetadataBag.Set` now copies the input dictionary once and passes a read-only wrapper over that copy to a private constructor. The public constructor still copies caller-owned dictionaries. Core tests cover prior snapshots, ordinal keys, mutation of exported copies, invalid inputs, and the JSON `Items` shape and round trip.

## Comparison

- Baseline `693b04e5f2a7e63344eaa092b29c398478cf41e7` with the same benchmark source added locally.
- Candidate source and benchmark match implementation commit `e56cc9a419bc142d1124d4612d81a945dacbc613`.
- Both runs used BenchmarkDotNet 0.15.8, .NET SDK 10.0.401, .NET 10.0.12 x64 RyuJIT, and the same Debian 13 host with an AMD EPYC 9V74 CPU.
- Each run used one launch, three warmup iterations and five measured iterations targeting 200 ms. Each operation starts from a prebuilt bag of the given size. Gen0 counts are collections per 1,000 operations. Time columns show mean ± standard deviation and median in nanoseconds per operation. Timing is local microbenchmark evidence.

| Operation | Keys | Bytes/op | Gen0 | Mean ± SD, ns/op | Median, ns/op |
| --- | ---: | ---: | ---: | ---: | ---: |
| Add | 0 | 496 → 280 | 0.0293 → 0.0167 | 79.09 ± 1.39 → 35.92 ± 0.45 | 79.29 → 36.06 |
| Add | 1 | 552 → 336 | 0.0329 → 0.0200 | 108.62 ± 0.51 → 64.50 ± 0.37 | 108.63 → 64.53 |
| Replace | 1 | 552 → 336 | 0.0328 → 0.0200 | 103.44 ± 0.70 → 64.31 ± 0.49 | 103.56 → 64.26 |
| Add | 8 | 1,000 → 560 | 0.0587 → 0.0334 | 244.19 ± 7.43 → 153.33 ± 0.49 | 244.23 → 153.52 |
| Replace | 8 | 1,000 → 560 | 0.0597 → 0.0332 | 237.03 ± 1.08 → 158.51 ± 1.53 | 237.41 → 158.87 |
| Add | 64 | 4,360 → 2,240 | 0.2587 → 0.1337 | 1,448.21 ± 24.47 → 891.17 ± 10.88 | 1,442 → 888.59 |
| Replace | 64 | 4,360 → 2,240 | 0.2577 → 0.1282 | 1,385.92 ± 9.19 → 923.31 ± 9.34 | 1,387 → 925.56 |

Run the same command with `MetadataBagBenchmarks.cs` present on both source revisions and use a separate artifacts directory for each run.

```bash
dotnet run -c Release --project benchmarks/SmartPipe.Benchmarks -- \
  --filter '*MetadataBagBenchmarks*' --artifacts artifacts/metadata-bag \
  --warmupCount 3 --iterationCount 5 --iterationTime 200 --launchCount 1
```

## Local verification

- The Core test project passed locked restore and built in Release with warnings as errors. All 1,595 tests passed, including source-generated dead-letter serialization. All 11 MetadataBag tests also passed in Debug.
- Core packed locally as `2.2.1-dev.1` with Package Validation against `2.2.0`. A standalone project using the `core-direct` program restored the candidate with a fresh cache, repeated restore in locked mode, and passed Release build and execution.
- The candidate is ready for branch review. Hosted CI remains pending and package publication is outside this slice.
