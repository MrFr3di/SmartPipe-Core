using System.Buffers;
using SmartPipe.Extensions.Csv.Internal;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class CsvFramerBoundaryTests
{
    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(17061)]
    public async Task SplitTerminatorAndEscapedQuotes_PreserveOriginalTextAndReleaseChunks(int length)
    {
        var prefix = new string('s', length - 1);
        var first = prefix + "\r\n";
        var second = $"'{prefix}''inside\r\nquoted';other\r";
        var third = "one;two";
        var pool = new TrackingPool();
        using var input = new StringReader(first + second + third);
        var reader = new CsvLogicalRecordFramer(input, ';', '\'', second.Length, second.Length, 2,
            TestContext.Current.CancellationToken, pool);

        Assert.Equal(new CsvLogicalRecord(first, 1), await reader.ReadAsync());
        Assert.Empty(pool.Outstanding);
        Assert.Equal(new CsvLogicalRecord(second, 2), await reader.ReadAsync());
        Assert.Empty(pool.Outstanding);
        Assert.Equal(new CsvLogicalRecord(third, 2), await reader.ReadAsync());
        Assert.Null(await reader.ReadAsync());
        Assert.Empty(pool.Outstanding);
        Assert.Equal(second.Length, reader.PeakRetainedCharacters);
    }

    [Theory]
    [InlineData(false, 20_000)]
    [InlineData(true, 20_000)]
    [InlineData(false, 4097)]
    [InlineData(true, 4097)]
    public async Task IncompleteRecord_AlwaysReturnsRentalsOnFailureOrCancellation(bool cancel, int limit)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pool = new TrackingPool();
        using var input = new FaultAtEndReader(new string('x', 9107), cancel ? cts : null);
        var reader = new CsvLogicalRecordFramer(input, ',', '"', limit, limit, 2, cts.Token, pool);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadAsync());
        else
            await Assert.ThrowsAsync<IOException>(async () => await reader.ReadAsync());

        Assert.True(pool.RentCount > 0);
        Assert.Empty(pool.Outstanding);
        Assert.InRange(reader.PeakRetainedCharacters, 1, limit);
    }

    [Theory]
    [InlineData(8, 8, "record")]
    [InlineData(8, 4, "field")]
    [InlineData(8, 6, "field")]
    public async Task CombinedOverflow_ReportsFirstViolationAndRecovers(int record, int field, string violation)
    {
        using var input = new StringReader("1,1234567890123456789\r\n2,ok\n");
        var reader = new CsvLogicalRecordFramer(input, ',', '"', record, field, 2,
            TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () => await reader.ReadAsync());
        Assert.Contains(violation + " exceeded", error.Message);
        Assert.Equal(new CsvLogicalRecord("2,ok\n", 2), await reader.ReadAsync());
    }

    private sealed class TrackingPool : ArrayPool<char>
    {
        public HashSet<char[]> Outstanding { get; } = [];
        public int RentCount { get; private set; }

        public override char[] Rent(int minimumLength)
        {
            var buffer = new char[minimumLength];
            Assert.True(Outstanding.Add(buffer));
            RentCount++;
            return buffer;
        }

        public override void Return(char[] array, bool clearArray = false)
        {
            Assert.True(Outstanding.Remove(array));
            Assert.False(array.AsSpan().ContainsAnyExcept('\0'));
        }
    }

    private sealed class FaultAtEndReader(string content, CancellationTokenSource? cancel) : StringReader(content)
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (Peek() >= 0)
                return base.ReadAsync(buffer, cancellationToken);
            cancel?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromException<int>(new IOException("reader failed"));
        }
    }
}
