using System.Text;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class CsvStreamSourceTests
{
    [Theory]
    [InlineData(65001, false)]
    [InlineData(65001, true)]
    [InlineData(1200, true)]
    [InlineData(1201, true)]
    [InlineData(12000, true)]
    [InlineData(12001, true)]
    public async Task StreamSource_PreservesPrefixAndMultilineFields(int codePage, bool bom)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var bytes = encoding.GetBytes("Name,Age\r\n\"Ира\r\n李\",31\r\n");
        if (bom)
            bytes = [.. encoding.GetPreamble(), .. bytes];

        var opened = new List<SequentialInput>();
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
            new PipelineKey("csv-stream"),
            token =>
            {
                token.ThrowIfCancellationRequested();
                var stream = new SequentialInput(bytes);
                opened.Add(stream);
                return ValueTask.FromResult<Stream>(stream);
            },
            new CsvSourceOptions()).Build();

        Assert.Empty(opened);
        for (var i = 1; i <= 2; i++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            var results = new List<Person>();
            await foreach (var result in run.ReadResultsAsync())
            {
                Assert.True(result.IsSuccess);
                results.Add(result.Value!);
            }

            await run.Completion;
            Assert.Equal(new Person("Ира\r\n李", 31), Assert.Single(results));
            Assert.Equal(i, opened.Count);
            Assert.Equal(1, opened[^1].Disposals);
        }
    }

    [Fact]
    public async Task StreamSource_FailedProbeDisposesStream()
    {
        var input = new SequentialInput([]) { FailRead = true };
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
            new PipelineKey("failed-probe"),
            _ => ValueTask.FromResult<Stream>(input),
            new CsvSourceOptions()).Build();

        await Assert.ThrowsAsync<IOException>(() => definition.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, input.Disposals);
    }

    private sealed record Person(string Name, int Age);

    private sealed class SequentialInput(byte[] bytes) : MemoryStream(bytes)
    {
        public bool FailRead { get; init; }
        public int Disposals { get; private set; }
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => FailRead
                ? ValueTask.FromException<int>(new IOException("Probe failed"))
                : base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposals++;
            base.Dispose(disposing);
        }
    }
}
