#nullable enable

using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;
using SmartPipe.Core;
using SmartPipe.Extensions.OpenTelemetry;

namespace SmartPipe.Extensions.OpenTelemetry.Tests;

[Collection("otel-sdk-integration")]
public class SmartPipeTracingSdkIntegrationTests
{
    private static readonly HashSet<string> FrozenTagKeys =
    [
        "smartpipe.pipeline_id",
        "smartpipe.run_id",
        "smartpipe.trace_id",
        "smartpipe.stage_id",
        "smartpipe.stage_name",
        "smartpipe.parallelism",
        "smartpipe.input_capacity",
        "smartpipe.output_capacity",
    ];

    [Fact]
    public async Task CleanupFailure_ExportsErrorWithoutExceptionText()
    {
        var exported = new List<Activity>();
        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddSource(SmartPipeDiagnostics.ActivitySourceName)
            .AddInMemoryExporter(exported)
            .Build();
        var source = PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
            ValueTask.FromResult<IPipelineSource<int>>(new CleanupFailureSource()));
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("cleanup"), source).Build();
        var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.DisposeAsync().AsTask());
        Assert.Equal(PipelineRunState.Faulted, run.State);
        tracer.ForceFlush();
        var span = Assert.Single(exported, activity => activity.OperationName == "Pipeline.Run");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
        AssertAbsentFromExport(exported, "SP230_CLEANUP_CANARY");
    }

    private sealed class CleanupFailureSource : IPipelineSource<int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(CancellationToken ct = default) =>
            AsyncEnumerable.Empty<ProcessingEnvelope<int>>();
        public ValueTask DisposeAsync() => throw new InvalidOperationException("SP230_CLEANUP_CANARY");
    }

    [Fact]
    public async Task RegisteredSource_ExportsPipelineActivitiesWithPreservedOperationNames()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        await using (var run = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken))
            await run.Completion;

        tracerProvider.ForceFlush();

        exported.Should().NotBeEmpty();
        exported.Select(activity => activity.OperationName).Should().Contain("Pipeline.Run");
        exported.Select(activity => activity.OperationName).Should().Contain("Transform");
        exported.Should().OnlyContain(
            activity => activity.Source.Name == SmartPipeDiagnostics.ActivitySourceName,
            "no adapter wrapper span may be introduced");
    }

    [Fact]
    public async Task ExportedActivities_ContainOnlyTheFrozenOperationNames()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        await using (var run = SdkPipelineFixtures.StartPipeline(2, TestContext.Current.CancellationToken))
            await run.Completion;

        tracerProvider.ForceFlush();

        exported.Select(activity => activity.OperationName).Should()
            .OnlyContain(name => name == "Pipeline.Run" || name == "Transform");
    }

    [Fact]
    public async Task ParentPropagation_IsPreservedThroughSdkExport()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        using var parentSource = new ActivitySource("SmartPipe.Tests.Parent");
        var parentStopped = new List<Activity>();
        using var parentListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "SmartPipe.Tests.Parent",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => parentStopped.Add(activity),
        };
        ActivitySource.AddActivityListener(parentListener);

        using (var parent = parentSource.StartActivity("Parent.Operation")!)
        {
            await using var run = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken);
            await run.Completion;
        }

        tracerProvider.ForceFlush();

        var parentSpanId = parentStopped.Single().SpanId;
        var pipelineRunActivity = exported.Single(activity => activity.OperationName == "Pipeline.Run");
        pipelineRunActivity.ParentSpanId.Should().Be(parentSpanId);
    }

    [Fact]
    public async Task StatusSemantics_ArePreservedThroughSdkExport()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        await using (var success = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken))
            await success.Completion;
        await using (var failure = SdkPipelineFixtures.StartFailingPipeline(TestContext.Current.CancellationToken))
            await failure.Completion;

        tracerProvider.ForceFlush();

        exported.Where(activity => activity.OperationName == "Pipeline.Run")
            .Should().OnlyContain(activity => activity.Status == ActivityStatusCode.Ok);
        exported.Where(activity => activity.OperationName == "Transform")
            .Should().Contain(activity => activity.Status == ActivityStatusCode.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StageFailure_KeepsCallerErrorAndOmitsItFromSdkExport(bool throwException)
    {
        const string message = "SP230_TRACE_STAGE_CANARY";
        const string innerMessage = "SP230_TRACE_INNER_CANARY";
        var exception = new InvalidOperationException(message, new InvalidOperationException(innerMessage));
        var exported = new List<Activity>();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(SmartPipeDiagnostics.ActivitySourceName)
            .AddInMemoryExporter(exported)
            .Build();
        var cancellation = TestContext.Current.CancellationToken;

        await using (var run = PipelineBuilder
            .FromFactory<int>(_ => new ItemSource(1))
            .TransformFactory<int>(_ => new PrivacyTestTransformer(exception, throwException))
            .ToFactory(_ => new CountingSink(), cancellation))
        {
            var output = await run.Outputs.ReadAsync(cancellation);
            Assert.Equal(message, output.Result.Error?.Message);
            Assert.Same(exception, output.Result.Error?.InnerException);
            await run.Completion;
        }

        tracerProvider.ForceFlush();
        var stage = Assert.Single(exported, activity => activity.OperationName == "Transform");
        Assert.Equal(ActivityStatusCode.Error, stage.Status);
        Assert.Null(stage.StatusDescription);
        AssertAbsentFromExport(exported, message);
        AssertAbsentFromExport(exported, innerMessage);
    }

    [Fact]
    public async Task SourceFault_KeepsCallerExceptionAndOmitsItFromSdkExport()
    {
        const string message = "SP230_TRACE_RUN_CANARY";
        var exception = new InvalidOperationException(message);
        var exported = new List<Activity>();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(SmartPipeDiagnostics.ActivitySourceName)
            .AddInMemoryExporter(exported)
            .Build();

        var source = PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
            ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(FaultedRecords(exception))));
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("otel-faulted-source"), source).Build();
        await using (var run = await definition.StartAsync(TestContext.Current.CancellationToken))
        {
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion);
            Assert.Same(exception, observed);
        }

        tracerProvider.ForceFlush();
        var pipeline = Assert.Single(exported, activity => activity.OperationName == "Pipeline.Run");
        Assert.Equal(ActivityStatusCode.Error, pipeline.Status);
        Assert.Null(pipeline.StatusDescription);
        AssertAbsentFromExport(exported, message);

        static async IAsyncEnumerable<int> FaultedRecords(Exception failure)
        {
            yield return await Task.FromException<int>(failure);
        }
    }

    [Fact]
    public async Task ReplacingProvider_StopsExportToDisposedProvider()
    {
        static async Task ExportRunAsync(List<Activity> exported)
        {
            var services = new ServiceCollection();
            services.AddOpenTelemetry()
                .WithTracing(builder => builder.AddInMemoryExporter(exported))
                .AddSmartPipeInstrumentation();
            using var provider = services.BuildServiceProvider();
            var tracer = provider.GetRequiredService<TracerProvider>();
            await using var run = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken);
            await run.Completion;
            tracer.ForceFlush().Should().BeTrue();
        }

        var first = new List<Activity>();
        var second = new List<Activity>();
        await ExportRunAsync(first);
        var original = first.ToArray();
        await ExportRunAsync(second);
        first.Should().Equal(original);
        first.Count(activity => activity.OperationName == "Pipeline.Run").Should().Be(1);
        second.Count(activity => activity.OperationName == "Pipeline.Run").Should().Be(1);
    }

    [Fact]
    public async Task RepeatedSuccessfulRegistration_DoesNotDuplicateSpans()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        var builder = services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported));
        builder.AddSmartPipeInstrumentation();
        builder.AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        await using (var run = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken))
            await run.Completion;

        tracerProvider.ForceFlush();

        exported.Count(activity => activity.OperationName == "Pipeline.Run").Should().Be(1);
        exported.Count(activity => activity.OperationName == "Transform").Should().Be(1);
    }

    [Fact]
    public async Task ExportedActivities_CarryOnlyFrozenTagKeys()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        await using (var run = SdkPipelineFixtures.StartPipeline(1, TestContext.Current.CancellationToken))
            await run.Completion;

        tracerProvider.ForceFlush();

        foreach (var activity in exported)
        {
            foreach (var tag in activity.TagObjects)
            {
                FrozenTagKeys.Should().Contain(tag.Key,
                    "activity tags must stay within the frozen low-cardinality contract");
            }
        }

        var tagKeys = exported.SelectMany(activity => activity.TagObjects)
            .Select(tag => tag.Key)
            .ToArray();
        tagKeys.Should().NotContain(key =>
            key.Contains("payload", StringComparison.OrdinalIgnoreCase)
            || key.Contains("error", StringComparison.OrdinalIgnoreCase)
            || key.Contains("exception", StringComparison.OrdinalIgnoreCase)
            || key.Contains("identity", StringComparison.OrdinalIgnoreCase)
            || key.Contains("uri", StringComparison.OrdinalIgnoreCase)
            || key.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || key.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Cancellation_PreservesCoreErrorStatusBehavior()
    {
        var exported = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddInMemoryExporter(exported))
            .AddSmartPipeInstrumentation();

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();

        using var cts = new CancellationTokenSource();
        await using var run = SdkPipelineFixtures.StartInfinitePipeline(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion);

        tracerProvider.ForceFlush();

        var pipelineRunActivity = exported.Single(activity => activity.OperationName == "Pipeline.Run");
        pipelineRunActivity.Status.Should().Be(ActivityStatusCode.Error);
        pipelineRunActivity.StatusDescription.Should().BeNull();
    }

    private static void AssertAbsentFromExport(IEnumerable<Activity> exported, string canary)
    {
        foreach (var activity in exported)
        {
            Assert.DoesNotContain(canary, activity.StatusDescription ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(activity.TagObjects, pair => ContainsCanary(pair.Value));
            foreach (var activityEvent in activity.Events)
            {
                Assert.DoesNotContain(canary, activityEvent.Name, StringComparison.Ordinal);
                Assert.DoesNotContain(activityEvent.Tags, pair => ContainsCanary(pair.Value));
            }
        }

        bool ContainsCanary(object? value) => value is string text && text.Contains(canary, StringComparison.Ordinal);
    }

    private sealed class PrivacyTestTransformer(Exception failure, bool throwException) : IPipelineTransformer<int, int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            if (throwException)
                throw failure;

            var error = new SmartPipeError(failure.Message, ErrorType.Permanent, "StageFailure", failure);
            return ValueTask.FromResult(StageResult<int>.Failure(error));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
