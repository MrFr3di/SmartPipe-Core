# S11A HTTP source allocation evidence

Each HTTP source enumeration formats its activation `RunId` when the first
record is read and uses that string for subsequent records in the same
enumeration. The source continues to use the activation pipeline key, a local
trace counter starting at one, and the existing envelope creation path.

All 40 HTTP tests passed in Release. The concurrent run test verifies separate
run IDs, trace sequences and response disposal. The cancellation test verifies
the first envelope and disposal of the reader, response and factory client.

## Comparison

BenchmarkDotNet 0.15.8 measured both versions on Debian 13 with .NET SDK
10.0.401 and .NET 10.0.12. Each request carries 1,024 records. The test handler
and loopback HTTP server supply the same response body. Each case used one
launch, three warmup iterations and five measured iterations targeting 200 ms.

- Baseline source at `693b04e5f2a7e63344eaa092b29c398478cf41e7`.
- Candidate source blob `5ada83a054c143a6507919e43574d06235d655e4`.
- Shared benchmark source blob `7363e469b2c653bd91a0c812fc99d7133b3735b3`.

| Transport | Allocated bytes per record | Gen0 per 1,000 records | Mean ± SD, ns per record | Median, ns per record |
| --- | ---: | ---: | ---: | ---: |
| In-memory HTTP handler | 269 → 181 | 0.0159 → 0.0108 | 110.4 ± 1.03 → 102.9 ± 0.61 | 110.39 → 102.91 |
| Loopback HTTP | 303 → 215 | 0.0172 → 0.0127 | 406.0 ± 33.03 → 410.3 ± 14.75 | 411.83 → 408.51 |

Both cases allocated 88 fewer bytes per record. The loopback timing varied
across iterations and showed no reliable speed change in this run.

Run the same benchmark project on both revisions with the HTTP project reference,
lock file and benchmark source included on both. Use a separate artifact path
for each run.

```bash
dotnet run -c Release --project benchmarks/SmartPipe.Benchmarks -- \
  --filter '*HttpSourceCorrelationBenchmarks*' --artifacts artifacts/http-correlation \
  --warmupCount 3 --iterationCount 5 --iterationTime 200 --launchCount 1
```
