using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv.Internal;
using SmartPipe.Shared;

namespace SmartPipe.Extensions.Csv;

internal sealed class StrictCsvFileSource<T> : IPipelineSource<T>
{
    private const string MappingCategory = "mapping";
    private readonly string _path;
    private readonly CsvSourceOptionsSnapshot _options;
    private readonly CsvMapRegistration<T> _map;
    private readonly ILogger<StrictCsvFileSource<T>>? _logger;
    private readonly CancellationToken _activationCancellationToken;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);

    private readonly Func<string, CsvSourceOptionsSnapshot, CancellationToken, ValueTask<TextReader>> _readerFactory;
    private readonly Func<CancellationToken, ValueTask<Stream>>? _openStream;
    private readonly Func<CsvLogicalRecordFramer, CancellationToken, CsvBoundedRecordTextReader> _bridgeFactory;
    private readonly object _disposeSync = new();

    private TextReader? _reader;
    private Stream? _ownedStream;
    private CsvBoundedRecordTextReader? _bridge;
    private CsvReader? _csv;
    private long _recordIndex;
    // Null while reading the header or when recovery is disabled.
    private bool? _badData;
    private bool _initialized;
    private bool _disposed;
    private Task? _disposeTask;

    public StrictCsvFileSource(
        string path,
        CsvSourceOptionsSnapshot options,
        CsvMapRegistration<T> map,
        ILogger<StrictCsvFileSource<T>>? logger,
        CancellationToken activationCancellationToken,
        Func<string, CsvSourceOptionsSnapshot, CancellationToken, ValueTask<TextReader>>? readerFactory = null,
        Func<CsvLogicalRecordFramer, CancellationToken, CsvBoundedRecordTextReader>? bridgeFactory = null,
        Func<CancellationToken, ValueTask<Stream>>? openStream = null)
    {
        _path = path;
        _options = options;
        _map = map;
        _logger = logger;
        _activationCancellationToken = activationCancellationToken;
        _readerFactory = readerFactory ?? OpenReaderAsync;
        _openStream = openStream;
        _bridgeFactory = bridgeFactory ?? (static (framer, cancellationToken) =>
            new CsvBoundedRecordTextReader(framer, cancellationToken));
    }

    public async ValueTask InitializeAsync(CancellationToken ct = default)
    {
        await _initializeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
                return;

            using var linked = CreateLinkedCancellation(ct, out var cancellationToken);
            if (_openStream is null)
                _reader = await _readerFactory(_path, _options, cancellationToken).ConfigureAwait(false);
            else
                (_reader, _ownedStream) = await CsvStrictEncoding.OpenStreamReaderAsync(
                    _openStream, _options, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _bridge = _bridgeFactory(
                new CsvLogicalRecordFramer(
                    _reader,
                    _options.Delimiter,
                    _options.Quote,
                    _options.MaxRecordSizeCharacters,
                    _options.MaxFieldSizeCharacters,
                    _options.MaxColumnCount,
                    cancellationToken),
                cancellationToken);
            _csv = new CsvReader(_bridge, CreateConfiguration(), leaveOpen: true);
            _map.Register(_csv.Context);
            _initialized = true;
        }
        catch (Exception primaryFailure)
        {
            var cleanupFailures = await DisposeResourcesAsync().ConfigureAwait(false);
            ThrowFailures(primaryFailure, cleanupFailures);
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            throw;
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    public async IAsyncEnumerable<ProcessingEnvelope<T>> ReadEnvelopesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var linkedCancellation = CreateLinkedCancellation(ct, out var cancellationToken);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var csv = _csv
            ?? throw new InvalidOperationException("CSV source initialization did not create its CsvReader.");
        _recordIndex = 0;
        var recovery = _options.InvalidRecordBehavior == CsvInvalidRecordBehavior.SkipAndLog
            ? new InvalidRecordTracker(_options.MaxInvalidRecords, _options.MaxInvalidRatio, _options.OnInvalidRecord)
            : null;
        Exception? primaryFailure = null;

        void Reject(long index, string category, InvalidRecordReason reason)
        {
            try
            {
                recovery!.Reject(index, reason, _options.HasHeaderRecord);
                LogSkipped(index, category);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception failure)
            {
                // User callbacks and logging failures must never be treated as malformed CSV.
                primaryFailure = failure;
                throw;
            }
        }

        try
        {
            if (_options.HasHeaderRecord)
            {
                try
                {
                    if (!await CsvRecordReader.ReadAsync(csv, cancellationToken).ConfigureAwait(false))
                        yield break;
                    _recordIndex++;
                    csv.ReadHeader();
                    csv.ValidateHeader<T>();
                }
                catch (Exception exception) when (exception is CsvHelperException or InvalidDataException)
                {
                    primaryFailure = CreateHeaderException(exception);
                }
                catch (Exception exception)
                {
                    primaryFailure = exception;
                }
            }

            if (_options.InvalidRecordBehavior == CsvInvalidRecordBehavior.SkipAndLog)
                _bridge!.OnSkippedLimit = () => Reject(++_recordIndex, "limit", InvalidRecordReason.Limit);

            while (primaryFailure is null)
            {
                ProcessingEnvelope<T>? envelope;
                try
                {
                    if (recovery is not null)
                        _badData = false;
                    if (!await CsvRecordReader.ReadAsync(csv, cancellationToken).ConfigureAwait(false))
                        break;

                    _recordIndex++;
                    envelope = MapRecord(csv, _recordIndex);
                    if (_badData is true)
                    {
                        Reject(_recordIndex, "reading", InvalidRecordReason.InvalidFormat);
                        continue;
                    }
                    if (envelope is null)
                        Reject(_recordIndex, MappingCategory, InvalidRecordReason.Mapping);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (InvalidDataException exception) when (
                    primaryFailure is null && exception.Data[CsvLogicalRecordFramer.FailureKindDataKey] is string kind)
                {
                    var category = kind == CsvLogicalRecordFramer.LimitFailureKind ? "limit" : "framing";
                    primaryFailure = CreateDataException(_recordIndex + 1, exception, category);
                    break;
                }
                catch (CsvHelperException exception) when (primaryFailure is null)
                {
                    _recordIndex++;
                    if (_options.InvalidRecordBehavior == CsvInvalidRecordBehavior.Throw)
                        primaryFailure = CreateDataException(_recordIndex, exception, "reading");
                    else
                        Reject(_recordIndex, "reading", InvalidRecordReason.InvalidFormat);
                    continue;
                }
                catch (Exception exception)
                {
                    primaryFailure = exception;
                    break;
                }

                if (envelope is not null)
                    yield return envelope;
            }
        }
        finally
        {
            var cleanupFailures = await DisposeResourcesAsync().ConfigureAwait(false);
            ThrowFailures(primaryFailure, cleanupFailures);
        }

        if (primaryFailure is not null)
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
    }

    private ProcessingEnvelope<T>? MapRecord(CsvReader csv, long recordIndex)
    {
        try
        {
            var value = csv.GetRecord<T>();
            if (value is null)
                throw new InvalidDataException("CSV record mapped to null.");
            return ProcessingEnvelope<T>.Create(value);
        }
        catch (Exception exception) when (exception is CsvHelperException or InvalidDataException)
        {
            if (_options.InvalidRecordBehavior == CsvInvalidRecordBehavior.Throw)
                throw CreateDataException(recordIndex, exception, MappingCategory);
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? starter = null;
        Task task;
        lock (_disposeSync)
        {
            if (_disposeTask is null)
            {
                starter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = starter.Task;
            }

            task = _disposeTask;
        }

        if (starter is not null)
            _ = RunDisposeAsync(starter);

        return new ValueTask(task);
    }

    private async Task RunDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.SetResult();
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _initializeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            var cleanupFailures = await DisposeResourcesAsync().ConfigureAwait(false);
            ThrowFailures(null, cleanupFailures);
        }
        finally
        {
            _initializeGate.Release();
            _initializeGate.Dispose();
        }
    }

    private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        var bridge = _bridge
            ?? throw new InvalidOperationException("CSV source initialization did not create its record bridge.");
        bridge.SetDefaultCancellationToken(cancellationToken);
    }

    private void LogSkipped(long recordIndex, string category) =>
        _logger!.LogWarning(
            "Skipping CSV record {RecordIndex} during {FailureCategory}.",
            recordIndex,
            category);

    private static InvalidDataException CreateHeaderException(Exception exception) =>
        new("CSV header validation failed.", exception);

    private static InvalidDataException CreateDataException(long recordIndex, Exception exception, string category) =>
        new($"CSV record {recordIndex} failed during {category}.", exception);

    private CsvConfiguration CreateConfiguration()
    {
        var configuration = new CsvConfiguration(_options.Culture)
        {
            Mode = CsvMode.RFC4180,
            Delimiter = _options.Delimiter.ToString(),
            Quote = _options.Quote,
            Escape = _options.Quote,
            DetectDelimiter = false,
            AllowComments = false,
            TrimOptions = TrimOptions.None,
            HasHeaderRecord = _options.HasHeaderRecord,
            IgnoreBlankLines = _options.IgnoreBlankLines,
            DetectColumnCountChanges = _options.DetectColumnCountChanges,
            MaxFieldSize = _options.MaxFieldSizeCharacters,
            BufferSize = _options.BufferSize,
            ExceptionMessagesContainRawData = false,
            BadDataFound = _ =>
            {
                if (_badData is null)
                    throw new InvalidDataException("CSV bad data.");
                // Let CsvHelper finish the field so its parser is ready for the next row.
                _badData = true;
            },
        };

        if (_options.MissingFieldBehavior == CsvMissingFieldBehavior.UseDefault)
            configuration.MissingFieldFound = null;
        if (_options.HeaderValidationBehavior == CsvHeaderValidationBehavior.Ignore)
            configuration.HeaderValidated = null;

        return configuration;
    }

    private async ValueTask<IReadOnlyList<Exception>> DisposeResourcesAsync()
    {
        var failures = new List<Exception>();
        var csv = Interlocked.Exchange(ref _csv, null);
        try
        {
            csv?.Dispose();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        var bridge = Interlocked.Exchange(ref _bridge, null);
        try
        {
            bridge?.Dispose();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        var reader = Interlocked.Exchange(ref _reader, null);
        try
        {
            reader?.Dispose();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        var stream = Interlocked.Exchange(ref _ownedStream, null);
        try
        {
            if (stream is not null)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        _initialized = false;
        return failures;
    }

    private static async ValueTask<TextReader> OpenReaderAsync(
        string path,
        CsvSourceOptionsSnapshot options,
        CancellationToken cancellationToken) =>
        await CsvStrictEncoding.OpenReaderAsync(path, options, cancellationToken).ConfigureAwait(false);

    private static void ThrowFailures(Exception? primaryFailure, IReadOnlyList<Exception> cleanupFailures)
    {
        if (primaryFailure is not null)
        {
            if (cleanupFailures.Count != 0)
                throw new AggregateException(
                    "CSV operation failed and cleanup also failed.",
                    new[] { primaryFailure }.Concat(cleanupFailures));

            return;
        }

        if (cleanupFailures.Count == 1)
            ExceptionDispatchInfo.Capture(cleanupFailures[0]).Throw();
        if (cleanupFailures.Count > 1)
            throw new AggregateException("CSV cleanup failed.", cleanupFailures);
    }

    private CancellationTokenSource? CreateLinkedCancellation(
        CancellationToken requested,
        out CancellationToken effective)
    {
        if (!_activationCancellationToken.CanBeCanceled)
        {
            effective = requested;
            return null;
        }

        if (!requested.CanBeCanceled || requested == _activationCancellationToken)
        {
            effective = _activationCancellationToken;
            return null;
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _activationCancellationToken,
            requested);
        effective = linked.Token;
        return linked;
    }
}
