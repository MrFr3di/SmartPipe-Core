using System.Buffers;
using SmartPipe.Shared;

namespace SmartPipe.Extensions.Csv.Internal;

/// <summary>
/// Frames the fixed RFC4180-style CSV profile into bounded logical records.
/// </summary>
/// <remarks>
/// This type only recognizes field boundaries and quoted newlines. CsvHelper remains responsible for
/// headers, conversion, mapping, and business validation.
/// </remarks>
internal sealed class CsvLogicalRecordFramer
{
    internal const string FailureKindDataKey = "SmartPipe.CsvFailureKind";
    internal const string LimitFailureKind = "limit";
    internal const string UnrecoverableFailureKind = "unrecoverable";
    private const int ReadBufferLength = 256;
    private const int RetentionChunkLength = 4 * 1024;

    private readonly TextReader _reader;
    private readonly char _delimiter;
    private readonly char _quote;
    private readonly int _maxRecordSizeCharacters;
    private readonly int _maxFieldSizeCharacters;
    private readonly int _maxColumnCount;
    private readonly CancellationToken _defaultCancellationToken;
    private readonly char[] _readBuffer = new char[ReadBufferLength];

    private int _readBufferOffset;
    private int _readBufferCount;
    private readonly PooledRecordBuffer<char> _retained;
    private bool _reachedEndOfInput;
    private bool _unrecoverable;
    private int _peakRetainedCharacters;

    public CsvLogicalRecordFramer(
        TextReader reader,
        char delimiter,
        char quote,
        int maxRecordSizeCharacters,
        int maxFieldSizeCharacters,
        int maxColumnCount,
        CancellationToken cancellationToken,
        ArrayPool<char>? pool = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (delimiter == quote)
            throw new ArgumentException("CSV delimiter and quote must be distinct.", nameof(delimiter));
        if (maxRecordSizeCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecordSizeCharacters));
        if (maxFieldSizeCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFieldSizeCharacters));
        if (maxFieldSizeCharacters > maxRecordSizeCharacters)
            throw new ArgumentException(
                "The field character limit cannot exceed the record character limit.",
                nameof(maxFieldSizeCharacters));
        if (maxColumnCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxColumnCount));

        _reader = reader;
        _delimiter = delimiter;
        _quote = quote;
        _maxRecordSizeCharacters = maxRecordSizeCharacters;
        _maxFieldSizeCharacters = maxFieldSizeCharacters;
        _maxColumnCount = maxColumnCount;
        _defaultCancellationToken = cancellationToken;
        _retained = new(maxRecordSizeCharacters, RetentionChunkLength, pool ?? ArrayPool<char>.Shared);
    }

    /// <summary>
    /// Gets the largest number of record characters retained by the framer at one time.
    /// </summary>
    internal int PeakRetainedCharacters => _peakRetainedCharacters;

    /// <summary>Reads one complete logical record, including its line terminator when present.</summary>
    public ValueTask<CsvLogicalRecord?> ReadAsync() => ReadAsync(_defaultCancellationToken);

    /// <summary>Reads one complete logical record using the supplied cancellation token for every read.</summary>
    public async ValueTask<CsvLogicalRecord?> ReadAsync(CancellationToken cancellationToken, bool recoverLimits = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_unrecoverable)
            throw CreateUnrecoverableException();
        if (_reachedEndOfInput)
            return null;

        var state = new RecordState(this);
        try
        {
            while (true)
            {
                if (_readBufferOffset == _readBufferCount)
                {
                    _readBufferCount = await _reader
                        .ReadAsync(_readBuffer.AsMemory(), cancellationToken)
                        .ConfigureAwait(false);
                    _readBufferOffset = 0;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_readBufferCount == 0)
                    {
                        _reachedEndOfInput = true;
                        if (state.InOpenQuote)
                        {
                            _unrecoverable = true;
                            throw CreateUnrecoverableException();
                        }

                        if (state.Length == 0 && state.Failure == CsvLimitFailure.None)
                            return null;
                        return Complete(state, default);
                    }
                }

                var start = _readBufferOffset;
                var complete = state.Scan(_readBuffer.AsSpan(start, _readBufferCount - start), out var consumed);
                _readBufferOffset += consumed;
                var segment = _readBuffer.AsSpan(start, consumed);
                if (complete)
                    return Complete(state, segment);

                // A terminal reader must not wait for another chunk once the limit is known.
                if (!recoverLimits && state.Failure != CsvLimitFailure.None)
                {
                    _unrecoverable = true;
                    throw CreateLimitException(state.Failure);
                }

                // Only a record crossing a read boundary needs temporary storage.
                // Keep scanning rejected input for its true boundary, including quoted newlines.
                if (state.Failure == CsvLimitFailure.None)
                {
                    _retained.Append(segment);
                    _peakRetainedCharacters = Math.Max(_peakRetainedCharacters, state.Length);
                }
                else
                {
                    _retained.Clear();
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            _retained.Clear();
        }
    }

    private CsvLogicalRecord Complete(RecordState state, ReadOnlySpan<char> tail)
    {
        if (state.Failure != CsvLimitFailure.None)
            throw CreateLimitException(state.Failure);

        _peakRetainedCharacters = Math.Max(_peakRetainedCharacters, state.Length);
        if (_retained.Length == 0)
            return new CsvLogicalRecord(tail.ToString(), state.ColumnCount);

        _retained.Append(tail);
        var text = string.Create(state.Length, _retained, static (target, buffer) => buffer.CopyPrefixTo(target));
        return new CsvLogicalRecord(text, state.ColumnCount);
    }

    // Only the characters that may change the framing state need individual inspection.
    // Charge quote characters to the field, and separators and terminators only to the record.
    private struct RecordState(CsvLogicalRecordFramer owner)
    {
        private enum Position { FieldStart, Unquoted, Quoted, AfterQuote, AfterCarriageReturn }

        private Position _position;
        private int _fieldLength;

        public int Length { get; private set; }
        public int ColumnCount { get; private set; } = 1;
        public CsvLimitFailure Failure { get; private set; }
        public readonly bool InOpenQuote => _position == Position.Quoted;

        public bool Scan(ReadOnlySpan<char> input, out int consumed)
        {
            consumed = 0;
            while (consumed < input.Length)
            {
                var current = input[consumed];
                if (_position == Position.AfterCarriageReturn)
                {
                    if (current == '\n')
                    {
                        ChargeSeparator();
                        consumed++;
                    }
                    return true;
                }

                if (_position == Position.Quoted)
                {
                    var quote = input[consumed..].IndexOf(owner._quote);
                    var length = quote < 0 ? input.Length - consumed : quote + 1;
                    ChargeField(length);
                    consumed += length;
                    if (quote >= 0)
                        _position = Position.AfterQuote;
                    continue;
                }

                if (_position is Position.FieldStart or Position.AfterQuote && current == owner._quote)
                {
                    // Both opening a quoted field and doubling a quote enter the quoted state.
                    ChargeField(1);
                    consumed++;
                    _position = Position.Quoted;
                    continue;
                }

                if (current == owner._delimiter)
                {
                    if (ColumnCount < owner._maxColumnCount)
                        ColumnCount++;
                    else if (Failure == CsvLimitFailure.None)
                        Failure = CsvLimitFailure.Columns;
                    ChargeSeparator();
                    consumed++;
                    _fieldLength = 0;
                    _position = Position.FieldStart;
                    continue;
                }

                if (current is '\r' or '\n')
                {
                    ChargeSeparator();
                    consumed++;
                    if (current == '\n')
                        return true;
                    _position = Position.AfterCarriageReturn;
                    continue;
                }

                // Quotes in an unquoted field are data for framing. CsvHelper validates them.
                var boundary = input[consumed..].IndexOfAny(owner._delimiter, '\r', '\n');
                var ordinary = boundary < 0 ? input.Length - consumed : boundary;
                ChargeField(ordinary);
                consumed += ordinary;
                _position = Position.Unquoted;
            }
            return false;
        }

        private void ChargeField(int count)
        {
            if (Failure != CsvLimitFailure.None)
                return;
            var fieldRemaining = owner._maxFieldSizeCharacters - _fieldLength;
            var recordRemaining = owner._maxRecordSizeCharacters - Length;
            if (count > fieldRemaining || count > recordRemaining)
            {
                // Preserve the first violation even when a whole run crosses both limits.
                Failure = fieldRemaining <= recordRemaining ? CsvLimitFailure.Field : CsvLimitFailure.Record;
                return;
            }

            Length += count;
            _fieldLength += count;
        }

        private void ChargeSeparator()
        {
            if (Failure != CsvLimitFailure.None)
                return;
            if (Length == owner._maxRecordSizeCharacters)
                Failure = CsvLimitFailure.Record;
            else
                Length++;
        }
    }

    private static InvalidDataException CreateLimitException(CsvLimitFailure failure)
    {
        var exception = new InvalidDataException(
            failure switch
            {
                CsvLimitFailure.Field => "CSV field exceeded the configured character limit.",
                CsvLimitFailure.Columns => "CSV logical record exceeded the configured column limit.",
                _ => "CSV logical record exceeded the configured character limit.",
            });
        exception.Data[FailureKindDataKey] = LimitFailureKind;
        return exception;
    }

    private static InvalidDataException CreateUnrecoverableException()
    {
        var exception = new InvalidDataException("CSV input ended inside an open quoted field.");
        exception.Data[FailureKindDataKey] = UnrecoverableFailureKind;
        return exception;
    }

    private enum CsvLimitFailure
    {
        None,
        Record,
        Field,
        Columns,
    }
}

internal readonly record struct CsvLogicalRecord(string Text, int ColumnCount);
