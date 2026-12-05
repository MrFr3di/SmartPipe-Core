# S13 resilience and lifecycle regression evidence

The layered resilience test uses a failing HTTP transport, a method-aware
`HttpClient` retry handler, an application-owned Polly transform decorator and
the Core stage retry policy. It counts every response and verifies that the
transport responses and owned transformer are disposed exactly once.

| Method | Core and Polly retries | Transform calls | Transport sends |
| --- | --- | ---: | ---: |
| GET | One retry per layer | 4 | 8 |
| POST | One retry per layer | 4 | 4 |
| POST | Disabled | 1 | 1 |

The test handler retries only GET on HTTP 503. The POST rows show how a retry
policy at an outer layer can still repeat the HTTP operation. The HTTP sink
suite already checks that its configured handler can repeat one logical sink
write with the same idempotency key.

The bounded output regression runs with one and two workers. It waits for
transforms and a buffered output, then cancels while the output channel uses
`Wait` at capacity one. Both cases reach the cancelled state and complete with
an `OperationCanceledException`. Existing drain, late-attempt disposal and retry
budget ownership suites cover the separate lifecycle paths.

All 56 Polly tests and all 92 runtime options tests passed in Release.
