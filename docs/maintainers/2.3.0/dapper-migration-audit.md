# S08 Dapper migration audit

| Legacy use | Canonical route | Compatibility result |
| --- | --- | --- |
| `DapperSelector<T>` with an `IDbConnection` implementation outside `DbConnection` | `QuerySource<T>` requires `DbDataSource` or a factory returning `DbConnection`. | DEFER removal. The tested synchronous `IDbConnection` fallback has no direct replacement. |
| Injected `DbConnection`, open or closed, with `leaveOpen: true` | A `QuerySource<T>` factory transfers ownership of its returned connection. | DEFER removal. The legacy selector leaves either injected connection usable after disposal. The canonical source disposes the per-run connection. |
| Injected `DbConnection` and `leaveOpen: false` | Produce a fresh connection from a factory, or borrow a `DbDataSource` that creates it. | Equivalent ownership when the application transfers the connection. The source releases its reader before its connection. |
| Command timeout, SQL and parameters | Set `DapperQueryOptions.CommandTimeoutSeconds`, pass SQL explicitly and return the parameters from a per-run factory. | Equivalent input intent. Validation timing and Dapper mapping exceptions can differ. The legacy selector builds its reflection map using property names and legacy conversions. |
| Explicit `DbDataReader` mapper | Supply `rowMapper` to `QuerySource<T>`. | Can preserve row projection and async reading. The public descriptor remains annotated for trimming and dynamic code because command binding can still use Dapper runtime features. |
| Multiple result sets | The modern descriptor reads the first result set. | Legacy also yields from one result set. Do not promise a multiple-result migration. |
| `DbSink<T>` accepting a caller-owned connection, including `leaveOpen` | The modern `CommandSink<T>` disposes its per-run connection. | DEFER removal. Legacy `DbSink<T>` closes according to `leaveOpen` and whether it opened the connection itself. |
| Legacy auto-INSERT | Use `CommandSink<T>` with explicit provider SQL and a parameter projector. | Table attributes, property inclusion, escaping, and generated SQL are observable legacy behavior. Migration needs the application's schema and query. |
| Batch/transaction and retries | `BatchCommandSink<T>` supports `PerBatch` through a run-owned connection. | This is a separate transaction contract. Canonical tests cover rollback, cleanup and lack of an implicit commit retry. A provider-specific borrowed-transaction migration is unverified. |

A source migration with a fresh connection looks like this:

```csharp
var source = DapperPipelineComponents.QuerySource<int>(
    dataSource,
    "SELECT id FROM orders WHERE customer_id = @CustomerId",
    new DapperQueryOptions { OperationName = "read-orders", CommandTimeoutSeconds = 30 },
    parametersFactory: _ => new { CustomerId = customerId },
    rowMapper: reader => reader.GetInt32(0));
```

A sink migration uses the application's SQL and a projector over each envelope:

```csharp
var sink = DapperPipelineComponents.CommandSink<Order>(
    dataSource,
    "INSERT INTO orders (id) VALUES (@Id)",
    new DapperSinkOptions { OperationName = "write-orders" },
    parameterFactory: envelope => new { envelope.Payload.Id });
```

Current tests exercise SQLite integration, invalid parameters, cancellation
during a read, early enumeration disposal, isolated connections across runs,
and exactly-once disposal. The tested synchronous legacy provider and borrowed
connection contracts have no equivalent on the current descriptor. Keep both
legacy types and their facade forwarders for 2.3.0. No row-mapping performance
claim is made for retained paths.
