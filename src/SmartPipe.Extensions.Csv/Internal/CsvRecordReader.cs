using CsvHelper;

namespace SmartPipe.Extensions.Csv.Internal;

internal static class CsvRecordReader
{
    internal static async ValueTask<bool> ReadAsync(CsvReader reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasRecord = await ReadParserAsync(reader).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return hasRecord;

        // CsvHelper 33 exposes only ReadAsync(). The bounded reader carries the
        // token through file I/O. Always join the parser before disposing it,
        // including when it reads an already buffered append header.
        static Task<bool> ReadParserAsync(CsvReader parser) => parser.ReadAsync();
    }
}
