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

    [Fact]
    public void DefaultResult_KeepsBooleanClassification()
    {
        var emitter = new PipelineOutputEmitter<int>(Channel.CreateUnbounded<PipelineOutput<int>>().Writer,
            new PipelineRuntimeOptions(), hasSink: true);
        Assert.True(emitter.ShouldEmit(default(PipelineResult<int>)));
        Assert.False(emitter.ShouldEmit(PipelineResultKind.Success));
    }
}
