# Logging

Install `SmartPipe.Extensions.Logging` for `LoggerSink<T>`. In SmartPipe 2.3.0,
the one-argument constructor emits the Information event `SmartPipeItem` (1000)
with the envelope trace identifier and no payload fields.

Pass `LoggerSinkOptions<T>` to omit the trace identifier or to select `Formatted`
with a caller-supplied projection. The configured cap bounds the resulting string
length in UTF-16 code units. A surrogate pair crossing the limit is omitted
in full. Select the fields the application can safely disclose in that projection.
The sink invokes it only when Information logging is enabled.

If an upgrade previously used `UnsafeRaw` or relied on the structured `@Value`
field, migrate to an explicit `Formatted` projection and update consumers of the
event. `UnsafeRaw` was removed in 2.3.0 and its former numeric value `2` is rejected.
