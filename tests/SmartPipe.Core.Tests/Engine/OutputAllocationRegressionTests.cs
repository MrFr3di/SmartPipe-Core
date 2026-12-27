using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
public sealed class OutputAllocationRegressionTests
{
    public static IEnumerable<object[]> Policies()
    {
        foreach (var sink in new[] { false, true })
            foreach (var kind in Enum.GetValues<PipelineResultKind>())
                foreach (var policy in Enum.GetValues<PipelineOutputPolicy>())
                    yield return [sink, kind, policy];
    }

    [Theory]
    [MemberData(nameof(Policies))]
    public void KindGate_MatchesTheResultClassificationForEveryPolicy(bool sink, PipelineResultKind kind, PipelineOutputPolicy policy)
    {
        var options = new PipelineRuntimeOptions { OutputPolicy = policy };
        var emitter = new PipelineOutputEmitter<int>(Channel.CreateUnbounded<PipelineOutput<int>>().Writer, options, sink);
        var result = kind switch
        {
            PipelineResultKind.Success => PipelineResult<int>.Success(7, 42),
            PipelineResultKind.Failure => PipelineResult<int>.Failure(new SmartPipeError("error", ErrorType.Permanent), 42),
            PipelineResultKind.Filtered => PipelineResult<int>.Filtered(42),
            PipelineResultKind.Skipped => PipelineResult<int>.Skipped(42),
            _ => throw new InvalidOperationException(),
        };
        var expected = policy switch
        {
            PipelineOutputPolicy.EmitAll => true,
            PipelineOutputPolicy.EmitFailuresOnly => kind == PipelineResultKind.Failure,
            PipelineOutputPolicy.SuppressSuccessWhenSinkAttached => !sink || kind != PipelineResultKind.Success,
            PipelineOutputPolicy.SuppressAllWhenSinkAttached => !sink,
            PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached => !sink || kind == PipelineResultKind.Failure,
            PipelineOutputPolicy.SuppressAll => false,
            _ => throw new InvalidOperationException(),
        };
        Assert.Equal(expected, emitter.ShouldEmit(result));
        Assert.Equal(expected, emitter.ShouldEmit(kind));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessWriter_HonorsEveryPolicyAndPreservesEnvelopeIdentity(bool sink)
    {
        var envelope = ProcessingEnvelope<int>.Create(17, "pipeline", "run", 41);
        foreach (var policy in Enum.GetValues<PipelineOutputPolicy>())
        {
            var channel = Channel.CreateBounded<PipelineOutput<int>>(1);
            var emitter = new PipelineOutputEmitter<int>(channel.Writer,
                new PipelineRuntimeOptions { OutputPolicy = policy }, sink);
            await emitter.WriteSuccessAsync(envelope, TestContext.Current.CancellationToken);
            var emitted = channel.Reader.TryRead(out var output);
            Assert.Equal(emitter.ShouldEmit(PipelineResultKind.Success), emitted);
            if (emitted)
            {
                Assert.Same(envelope, output!.Envelope);
                Assert.Equal(PipelineResult<int>.Success(17, 41), output.Result);
            }
        }
    }

    [Fact]
    public async Task SuccessWriter_FullChannelRemainsCancellableAndKeepsFirstResult()
    {
        var channel = Channel.CreateBounded<PipelineOutput<int>>(1);
        var emitter = new PipelineOutputEmitter<int>(channel.Writer, new PipelineRuntimeOptions(), false);
        var first = ProcessingEnvelope<int>.Create(1);
        await emitter.WriteSuccessAsync(first, TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var blocked = emitter.WriteSuccessAsync(ProcessingEnvelope<int>.Create(2), cts.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            blocked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(channel.Reader.TryRead(out var item));
        Assert.Same(first, item.Envelope);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public void DefaultResult_KeepsBooleanClassification()
    {
        var emitter = new PipelineOutputEmitter<int>(Channel.CreateUnbounded<PipelineOutput<int>>().Writer,
            new PipelineRuntimeOptions(), hasSink: true);
        Assert.True(emitter.ShouldEmit(default(PipelineResult<int>)));
        Assert.False(emitter.ShouldEmit(PipelineResultKind.Success));
    }
}
