using System.Runtime.CompilerServices;
using SmartPipe.Core;
using SmartPipe.Testing;

namespace SmartPipe.Testing.DirectConsumer;

internal static class Program
{
    private static async Task<int> Main()
    {
        var context = TestActivation.Create("testing-direct");
        await using var source = new TinySource();
        await source.InitializeAsync();
        var envelopes = await SourceReader.ReadEnvelopesAsync(source, 2);

        if (context.PipelineKey.Value != "testing-direct" ||
            context.RunId == Guid.Empty ||
            envelopes.Count != 1 ||
            envelopes[0].Payload != 42 ||
            source.DisposeCount != 0)
            return 1;

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var input = new ControlledSource<int>(capacity: 1);
        await using var sink = new RecordingSink<int>(maxItems: 1);
        var observer = new RecordingObserver(maxEvents: 32);
        var definition = PipelineDefinitionBuilder.From(new("orders"), PipelineComponent.Borrowed<IPipelineSource<int>>(input))
            .WithObserver(observer)
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1, OutputPolicy = PipelineOutputPolicy.EmitAll })
            .To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));

        await input.WriteEnvelopeAsync(envelopes[0], limit.Token);
        input.TryComplete();
        var report = await TestPipelineRunner.RunAsync(definition, maxResults: 1, limit.Token);
        if (report.SuccessCount != 1 || report.Metrics.ItemsProcessed != 1 ||
            sink.Snapshot().Single().Payload != 42 || report.Results.Single().TraceId != envelopes[0].TraceId ||
            observer.OverflowCount != 0 || !observer.Snapshot().OfType<PipelineCompletedEvent>().Any())
            return 1;

        Console.WriteLine("CONSUMER_OK testing-direct");
        return 0;
    }

    private sealed class TinySource : IPipelineSource<int>
    {
        private bool _initialized;

        public int DisposeCount { get; private set; }

        public ValueTask InitializeAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _initialized = true;
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!_initialized)
                throw new InvalidOperationException("The source has not been initialized.");
            yield return ProcessingEnvelope<int>.Create(42);
            await Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
