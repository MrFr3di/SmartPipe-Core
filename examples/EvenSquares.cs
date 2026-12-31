#:project ../src/SmartPipe.Extensions.Transforms/SmartPipe.Extensions.Transforms.csproj

using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

var pipeline = TransformPipeline.FromEnumerable(
        new PipelineKey("even-squares"), static () => Enumerable.Range(1, 6))
    .Where(new("even"), static n => n % 2 == 0)
    .Select(new("square"), static n => n * n)
    .Build();

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await foreach (var square in pipeline.ReadValuesAsync(limit.Token))
    Console.WriteLine(square);
