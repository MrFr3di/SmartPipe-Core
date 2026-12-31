using System.Threading.Channels;
using BenchmarkDotNet.Attributes;
using SmartPipe.Shared;

namespace SmartPipe.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Channels")]
public class ChannelWriteBenchmarks
{
    private const int Items = 1024;

    [Params(1, 4, 16)]
    public int PendingWrites { get; set; } = 1;

    [Benchmark(Baseline = true, OperationsPerInvoke = Items)]
    public Task<int> Framework() => SendAsync(protectCancellation: false);

    [Benchmark(OperationsPerInvoke = Items)]
    public Task<int> Owned() => SendAsync(protectCancellation: true);

    private async Task<int> SendAsync(bool protectCancellation)
    {
        if (PendingWrites <= 0 || Items % PendingWrites != 0)
            throw new InvalidOperationException("Each burst must divide the measured item count evenly.");

        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var channel = Channel.CreateBounded<int>(1);
        var pending = new ChannelWrite[PendingWrites];
        if (!channel.Writer.TryWrite(-1))
            throw new InvalidOperationException("Failed to fill the channel.");

        // A single producer queues a fixed burst before making room. Every measured
        // operation must actually block, independently of thread pool scheduling.
        for (var start = 0; start < Items; start += pending.Length)
        {
            for (var i = 0; i < pending.Length; i++)
            {
                var item = start + i;
                pending[i] = protectCancellation
                    ? ChannelWrite.Start(channel.Writer, item, token)
                    : new ChannelWrite(channel.Writer.WriteAsync(item, token));
                if (pending[i].IsCompleted)
                    throw new InvalidOperationException("Expected a pending write.");
            }

            for (var i = 0; i < pending.Length; i++)
            {
                if (!channel.Reader.TryRead(out var value) || value != start + i - 1)
                    throw new InvalidDataException("A pending item was lost or reordered.");
                await pending[i];
            }
        }

        if (!channel.Reader.TryRead(out var last) || last != Items - 1 || channel.Reader.TryRead(out _))
            throw new InvalidDataException("Unexpected channel tail.");
        return last;
    }
}
