using System.Buffers;
using System.Text;
using SmartPipe.Shared.JsonFraming;

namespace SmartPipe.Extensions.Tests;

public sealed class Utf8LineRecordReaderTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(8191)]
    [InlineData(8192)]
    public async Task RawBytes_AgreeWithPhysicalLineModelAcrossReads(int chunk)
    {
        var random = new Random(240);
        byte[] alphabet = [0xEF, 0xBB, 0xBF, 0xFF, 0, 9, 10, 13, 32, 32, 32, 48, 65];
        var noise = Enumerable.Range(0, 1024).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray();
        byte[][] prefixes = [[], [0xEF], [0xEF, 0xBB], [0xEF, 0xBB, 0xBF]];
        foreach (var prefix in prefixes)
        {
            byte[] data = [.. prefix, .. " \t\r\n\r\r\n \uFEFF \n\uFEFF0\n"u8, .. noise, .. "\n0\r"u8];
            foreach (var limit in new[] { 1, 2, 3, 5, 23, 1024 })
            {
                await using var stream = new ChunkedReadStream(data, chunk);
                var records = await ReadAllAsync(stream, limit);
                AssertEquivalent(ReferenceLines(data, limit), records);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4093)]
    [InlineData(8192)]
    public async Task LargeRecords_KeepExactLimitAndTrimOnlyAfterCountingRawBytes(int chunk)
    {
        const int limit = 65537;
        var payload = new string('x', limit - 5);
        var data = Encoding.UTF8.GetBytes(
            $"\uFEFF {payload}\t\r\n{new string(' ', limit + 1)}\n" +
            $"{payload}    \r\r\n{payload}      \n1\n{payload}     \r");
        await using var stream = new ChunkedReadStream(data, chunk);
        AssertEquivalent(ReferenceLines(data, limit), await ReadAllAsync(stream, limit));
    }

    [Fact]
    public async Task SplitInput_ReleasesStagingBeforePublishingEachOwnedRecord()
    {
        var pool = new TrackingPool();
        using var stream = new ChunkedReadStream("one\n1234567\r\ntwo\n"u8.ToArray(), 1);
        await using var reader = Utf8LineRecordReader.ReadAsync(
            stream, 6, TestContext.Current.CancellationToken, null, pool).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var first = reader.Current.Bytes;
        Assert.Empty(pool.Outstanding);
        Assert.True(await reader.MoveNextAsync());
        Assert.True(reader.Current.TooLarge);
        Assert.Empty(pool.Outstanding);
        Assert.True(await reader.MoveNextAsync());
        Assert.Empty(pool.Outstanding);
        Assert.Equal("two"u8.ToArray(), reader.Current.Bytes);
        Assert.Equal("one"u8.ToArray(), first);
        Assert.True(pool.RentCount > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialInput_ReturnsAllBlocksOnEarlyRejectionOrReadFailure(bool oversized)
    {
        var pool = new TrackingPool();
        using var stream = new FailingReadStream();
        await using var reader = Utf8LineRecordReader.ReadAsync(stream, oversized ? 9000 : 24000,
            TestContext.Current.CancellationToken, () => new InvalidDataException(), pool).GetAsyncEnumerator();
        if (oversized)
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        else
            await Assert.ThrowsAsync<IOException>(() => reader.MoveNextAsync().AsTask());
        Assert.True(pool.RentCount > 0);
        Assert.Empty(pool.Outstanding);
    }

    private sealed class FailingReadStream() : MemoryStream(Encoding.UTF8.GetBytes(new string('t', 20000)))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length
                ? ValueTask.FromException<int>(new IOException("reader failed"))
                : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        public HashSet<byte[]> Outstanding { get; } = [];
        public int RentCount { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            var result = new byte[minimumLength + 1];
            RentCount++;
            Assert.True(Outstanding.Add(result));
            return result;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.True(Outstanding.Remove(array));
            Assert.False(array.AsSpan().ContainsAnyExcept((byte)0));
        }
    }

    [Fact]
    public async Task CancellationDuringRead_PreventsReturningEvenTheFirstBufferedRecord()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new CancelOnReadStream(cts);
        await using var enumerator = Utf8LineRecordReader.ReadAsync(stream, 4, cts.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
    }

    private static List<Utf8LineRecord> ReferenceLines(byte[] data, int limit)
    {
        // Model the physical lines without using the framing implementation or a decoder.
        var expected = new List<Utf8LineRecord>();
        var first = 0;
        for (var i = 0; i <= data.Length; i++)
        {
            if (i < data.Length && data[i] != 10)
                continue;
            var end = i < data.Length && i > first && data[i - 1] == 13 ? i - 1 : i;
            var tooLarge = end - first > limit;
            var start = first == 0 && data.AsSpan(0, end).StartsWith("\uFEFF"u8) ? 3 : first;
            while (start < end && data[start] is 9 or 13 or 32)
                start++;
            while (end > start && data[end - 1] is 9 or 13 or 32)
                end--;
            if (start != end)
                expected.Add(new Utf8LineRecord(tooLarge ? [] : data[start..end], tooLarge));
            first = i + 1;
        }
        return expected;
    }

    private static void AssertEquivalent(IReadOnlyList<Utf8LineRecord> expected, IReadOnlyList<Utf8LineRecord> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].TooLarge, actual[i].TooLarge);
            Assert.Equal(expected[i].Bytes, actual[i].Bytes);
        }
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cts) : MemoryStream("0\n"u8.ToArray())
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span);
            cts.Cancel();
            return ValueTask.FromResult(count);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task SeededNdjsonCorpus_RespectsPhysicalBytesAndDrainsOversize(int chunk)
    {
        var random = new Random(23104);
        var lines = new List<string>();
        var values = new List<string>();
        var tokens = new[] { "é", "🙂", "\n", "\"", "\\", "漢", "a" };
        const int limit = 64;
        var options = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        for (var i = 0; i < 193; i++)
        {
            var value = string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => tokens[random.Next(tokens.Length)]));
            values.Add(value);
            var json = System.Text.Json.JsonSerializer.Serialize(value, options);
            lines.Add(json + new string(' ', limit + i % 3 - 1 - Encoding.UTF8.GetByteCount(json)));
        }
        var body = string.Concat(lines.Select((line, i) => line + (i == lines.Count - 1 ? "" : i % 2 == 0 ? "\r\n" : "\n")));
        await using var stream = new ChunkedReadStream(Encoding.UTF8.GetBytes(body), chunk);
        var records = await ReadAllAsync(stream, limit);
        Assert.Equal(lines.Count, records.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.Equal(i % 3 == 2, records[i].TooLarge);
            if (!records[i].TooLarge)
            {
                Assert.Equal(Encoding.UTF8.GetBytes(lines[i].TrimEnd(' ')), records[i].Bytes);
                Assert.Equal(values[i], System.Text.Json.JsonSerializer.Deserialize<string>(records[i].Bytes));
            }
        }
    }

    [Fact]
    public async Task TruncatedBomPrefixBeforeLf_IsReturnedForJsonValidation()
    {
        await using var stream = new MemoryStream([0xEF, (byte)'\n']);

        var record = Assert.Single(await ReadAllAsync(stream, 4));

        Assert.False(record.TooLarge);
        Assert.Equal([0xEF], record.Bytes);
    }

    [Fact]
    public async Task TruncatedBomPrefixAtEof_IsReturnedForJsonValidation()
    {
        await using var stream = new MemoryStream([0xEF, 0xBB]);

        var record = Assert.Single(await ReadAllAsync(stream, 4));

        Assert.False(record.TooLarge);
        Assert.Equal([0xEF, 0xBB], record.Bytes);
    }

    [Theory]
    [InlineData("12345\n", 5, false)]
    [InlineData("123456\n", 5, true)]
    public async Task RecordSizeBoundary_IsEnforced(string content, int limit, bool tooLarge)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var record = Assert.Single(await ReadAllAsync(stream, limit));
        Assert.Equal(tooLarge, record.TooLarge);
    }

    [Fact]
    public async Task ExactLimitRecord_WithCrLf_IsNotTooLarge()
    {
        var bytes = "\"abc\"\r\n"u8.ToArray();
        await using var stream = new MemoryStream(bytes);

        var records = await ReadAllAsync(stream, maxRecordSizeBytes: 5);

        var record = Assert.Single(records);
        Assert.False(record.TooLarge);
        Assert.Equal("\"abc\""u8.ToArray(), record.Bytes);
    }

    [Fact]
    public async Task OversizedWhitespaceOnlyLine_IsNotARecord()
    {
        await using var stream = new MemoryStream("          \r\n\"ok\"\n"u8.ToArray());

        var records = await ReadAllAsync(stream, maxRecordSizeBytes: 4);

        var record = Assert.Single(records);
        Assert.False(record.TooLarge);
        Assert.Equal("\"ok\""u8.ToArray(), record.Bytes);
    }

    [Fact]
    public async Task BomPlusOversizedWhitespaceFirstLine_IsNotARecord()
    {
        await using var stream = new MemoryStream("\uFEFF          \r\n\"ok\"\n"u8.ToArray());

        var records = await ReadAllAsync(stream, maxRecordSizeBytes: 4);

        var record = Assert.Single(records);
        Assert.False(record.TooLarge);
        Assert.Equal("\"ok\""u8.ToArray(), record.Bytes);
    }

    [Fact]
    public async Task Cancellation_InterruptsPendingRead()
    {
        await using var stream = new BlockingReadStream();
        using var cts = new CancellationTokenSource();
        await using var enumerator = Utf8LineRecordReader.ReadAsync(stream, 16, cts.Token).GetAsyncEnumerator();
        var moveNext = enumerator.MoveNextAsync().AsTask();

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveNext);
    }

    [Fact]
    public async Task OversizedRecord_IsDiscardedThroughLf_AndNextRecordIsReturned()
    {
        await using var stream = new MemoryStream("123456789\nnext\n"u8.ToArray());
        var records = await ReadAllAsync(stream, 4);
        Assert.True(records[0].TooLarge);
        Assert.Empty(records[0].Bytes);
        Assert.False(records[1].TooLarge);
        Assert.Equal("next"u8.ToArray(), records[1].Bytes);
    }

    [Fact]
    public async Task FinalRecordWithoutLf_IsReturned()
    {
        await using var stream = new MemoryStream("final"u8.ToArray());
        var record = Assert.Single(await ReadAllAsync(stream, 5));
        Assert.False(record.TooLarge);
        Assert.Equal("final"u8.ToArray(), record.Bytes);
    }

    [Fact]
    public async Task PartialMultibyteUtf8_IsPreservedWithoutDecoding()
    {
        var expected = Encoding.UTF8.GetBytes("\"ёж\"");
        await using var stream = new ChunkedReadStream([.. expected, (byte)'\n']);
        var record = Assert.Single(await ReadAllAsync(stream, expected.Length));
        Assert.False(record.TooLarge);
        Assert.Equal(expected, record.Bytes);
    }

    [Fact]
    public async Task BomBlankLineAndCrLfSplitAcrossReads_AreFramedCorrectly()
    {
        var bytes = Encoding.UTF8.GetPreamble()
            .Concat("  \r\n\"first\"\r\n\"second\"\n"u8.ToArray())
            .ToArray();
        await using var stream = new ChunkedReadStream(bytes);

        var records = await ReadAllAsync(stream, maxRecordSizeBytes: 16);

        Assert.Equal(2, records.Count);
        Assert.Equal("\"first\""u8.ToArray(), records[0].Bytes);
        Assert.Equal("\"second\""u8.ToArray(), records[1].Bytes);
        Assert.All(records, static record => Assert.False(record.TooLarge));
    }

    [Fact]
    public async Task ReturnedArray_IsOwnedAfterAdvancingAndDisposingIterator()
    {
        using var stream = new ChunkedReadStream("  first  \nsecond-longer\n"u8.ToArray());
        byte[] first;
        await using (var values = Utf8LineRecordReader.ReadAsync(stream, 32, default).GetAsyncEnumerator())
        {
            Assert.True(await values.MoveNextAsync());
            first = values.Current.Bytes;
            Assert.True(await values.MoveNextAsync());
            Assert.NotSame(first, values.Current.Bytes);
            Assert.Equal("second-longer"u8.ToArray(), values.Current.Bytes);
            Assert.False(await values.MoveNextAsync());
        }
        Assert.Equal("first"u8.ToArray(), first);
    }

    private static async Task<List<Utf8LineRecord>> ReadAllAsync(Stream stream, int maxRecordSizeBytes)
    {
        var records = new List<Utf8LineRecord>();
        await foreach (var record in Utf8LineRecordReader.ReadAsync(
            stream,
            maxRecordSizeBytes,
            TestContext.Current.CancellationToken))
        {
            records.Add(record);
        }
        return records;
    }

    private sealed class ChunkedReadStream(byte[] bytes, int chunk = 1) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken);
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                static _ => 0,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default));
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
