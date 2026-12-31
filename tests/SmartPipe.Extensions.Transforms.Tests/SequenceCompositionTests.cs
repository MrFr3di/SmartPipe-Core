using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class SequenceCompositionTests
{
    [Fact]
    public async Task FromEnumerable_AndTaps_AreLazyAndPreserveItemAndStageIdentity()
    {
        var calls = 0;
        var seen = new List<string?>();
        var definition = TransformPipeline.FromEnumerable<string?>(new("words"), () =>
            {
                calls++;
                return [null, "a", "bc"];
            })
            .Tap(new("observe"), seen.Add)
            .WhereNotNull(new("present"))
            .TapAsync(new("verify"), (value, token) =>
            {
                token.ThrowIfCancellationRequested();
                seen.Add(value.ToUpperInvariant());
                return ValueTask.CompletedTask;
            })
            .Select(new("length"), s => s.Length)
            .Build();

        Assert.Equal(0, calls);
        Assert.Equal(["observe", "present", "verify", "length"], definition.Stages.Select(s => s.Key.Value));
        for (var i = 1; i <= 2; i++)
        {
            seen.Clear();
            var results = new List<PipelineResult<int>>();
            await definition.ForEachAsync((result, _) =>
            {
                results.Add(result);
                return ValueTask.CompletedTask;
            }, TestContext.Current.CancellationToken);
            Assert.Equal(i, calls);
            Assert.Equal([null, "a", "A", "bc", "BC"], seen);
            Assert.Equal(PipelineResultKind.Filtered, results[0].Kind);
            Assert.Equal([1, 2], results.Skip(1).Select(r => r.Value));
        }
    }

    [Fact]
    public async Task WhereNotNull_RefinesNullableValuesAndReferencesInOneStageEach()
    {
        var values = new List<string>();
        var definition = TransformPipeline.FromEnumerable<int?>(new("nullable"), () => [0, null, 2])
            .WhereNotNull(new("value"))
            .Select(new("map"), i => i == 0 ? null : i.ToString())
            .WhereNotNull(new("ref"))
            .Tap(new("save"), values.Add)
            .Build();
        var kinds = new List<PipelineResultKind>();
        await definition.ForEachAsync((r, _) =>
        {
            kinds.Add(r.Kind);
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);
        Assert.Equal(["2"], values);
        Assert.Equal([PipelineResultKind.Filtered, PipelineResultKind.Filtered, PipelineResultKind.Success], kinds);
    }

    [Fact]
    public async Task Taps_PreserveReferenceAndUseStageFailurePolicy()
    {
        var item = new object();
        var error = new IOException();
        var definition = TransformPipeline.FromSingle(new("single"), () => item)
            .TapAsync(new("observe"), async (value, token) =>
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                Assert.Same(item, value);
            })
            .Tap(new("fail"), value =>
            {
                Assert.Same(item, value);
                throw error;
            })
            .Build();
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        var result = await run.ReadResultsAsync(TestContext.Current.CancellationToken).SingleAsync(TestContext.Current.CancellationToken);
        await run.Completion;
        Assert.True(result.IsFailure);
        Assert.Same(error, result.Error?.InnerException);
    }

    [Fact]
    public async Task LinqSource_ExpandsCollectionsBeforeAdmission()
    {
        var items = new object?[] { new[] { 1, 2 }, "ignored", null, new[] { 3 } };
        var definition = TransformPipeline.FromAsyncEnumerable(new("flatten"),
                () => items.ToAsyncEnumerable().OfType<int[]>().SelectMany(static numbers => numbers))
            .Select(new("nullable"), n => n == 1 ? null : (int?)n)
            .WhereNotNull(new("value"))
            .Select(new("plus"), n => n + 1)
            .Build();
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        var results = await run.ReadResultsAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        await run.Completion;
        Assert.Equal([3, 4], results.Where(r => r.IsSuccess).Select(r => r.Value));
        Assert.Equal(3, results.Select(r => r.TraceId).Distinct().Count());
    }

    [Fact]
    public void NullCallbacksFailBeforeActivation()
    {
        var source = TransformPipeline.FromSingle(new("one"), () => 1);
        Assert.Throws<ArgumentNullException>(() => TransformPipeline.FromSingle<int>(new("null"), null!));
        Assert.Throws<ArgumentNullException>(() => TransformPipeline.FromEnumerable<int>(new("null"), null!));
        Assert.Throws<ArgumentNullException>(() => source.Tap(new("null"), null!));
        Assert.Throws<ArgumentNullException>(() => source.TapAsync(new("null"), null!));
    }
}
