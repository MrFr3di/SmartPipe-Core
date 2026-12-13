using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

// Source-only extension. The shared harness still compiles against NuGet 2.3.0
// without access to the experimental internal configuration.
internal static partial class SpxPracticalBaseline
{
    internal static Task WriteWeightedAsync(string mode, string path) =>
        WriteWeightedQualificationAsync("payload128", mode, path);

    internal static Task WriteWeightedQualificationAsync(string scenario, string mode, string path)
    {
        const long limit = 4L * 1024 * 1024;
        return WriteAsync("weighted", scenario, mode, path, new PipelineRuntimeOptions
        {
            MaxConcurrency = Workers,
            InputCapacity = 128,
            InputFullMode = BoundedChannelFullMode.Wait,
            OutputPolicy = PipelineOutputPolicy.SuppressSuccessWhenSinkAttached,
            InputWeightBudget = new InputWeightBudget<Item>(limit, static item => item.Payload.LongLength),
        }, limit);
    }
}
