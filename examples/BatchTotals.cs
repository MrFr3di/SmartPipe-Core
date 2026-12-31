#:project ../src/SmartPipe.Extensions.Transforms/SmartPipe.Extensions.Transforms.csproj

using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var input = TransformPipeline.FromEnumerable<int?>(new("rows"), static () => [1, null, 2, 3])
    .WhereNotNull(new("present"))
    .Build();

var totals = TransformPipeline.FromAsyncEnumerable(new("batches"),
        () => input.ReadValuesAsync().BatchAsync(2))
    .Select(new("sum"), static batch => batch.Sum())
    .Build();

Console.WriteLine(string.Join(", ", await totals.ToListAsync(2, limit.Token)));
