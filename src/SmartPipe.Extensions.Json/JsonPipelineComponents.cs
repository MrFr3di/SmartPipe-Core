#nullable enable

using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Selectors;
using SmartPipe.Extensions.Sinks;
using SmartPipe.Extensions.Transforms;

namespace SmartPipe.Extensions.Json;

/// <summary>Creates runtime-owned JSON pipeline components.</summary>
public static class JsonPipelineComponents
{
    /// <summary>Creates a forward-only NDJSON source without requiring collection metadata.</summary>
    /// <remarks>Each enumeration owns its input. Auto selects NDJSON without probing the stream.</remarks>
    public static PipelineComponent<IPipelineSource<T>> NdjsonStreamSource<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<T> itemTypeInfo,
        JsonFileSourceOptions? options = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        options ??= new JsonFileSourceOptions();
        if (options.Format is not (JsonFileFormat.Auto or JsonFileFormat.Ndjson))
            throw new ArgumentException("Only NDJSON records are supported.", nameof(options));
        var validated = JsonInputOptionsValidator.Validate(
            options with { Format = JsonFileFormat.Ndjson }, loggerFactory is not null);
        var metadata = JsonMetadataSnapshot.ForValue(itemTypeInfo, validated.MaxDepth);
        return PipelineComponent.RuntimeOwned<IPipelineSource<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<T>>(
                new JsonFileSource<T>(openStream, metadata, validated, loggerFactory?.CreateLogger<JsonFileSource<T>>())));
    }

    /// <summary>Reads an explicitly framed JSON stream without seeking.</summary>
    /// <remarks>Each enumeration calls the factory once and owns the returned readable stream.
    /// Return a fresh stream positioned at the first byte. Auto detection requires a seekable file.</remarks>
    public static PipelineComponent<IPipelineSource<T>> StreamSource<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> batchTypeInfo,
        JsonFileSourceOptions options,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var validatedOptions = JsonInputOptionsValidator.Validate(options, loggerFactory is not null);
        if (validatedOptions.Format == JsonFileFormat.Auto)
            throw new ArgumentException("Specify Array, Ndjson or BatchJsonLines for stream input.", nameof(options));

        var metadata = JsonMetadataSnapshot.ForFile(itemTypeInfo, batchTypeInfo, validatedOptions.MaxDepth);
        return PipelineComponent.RuntimeOwned<IPipelineSource<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<T>>(
                new JsonFileSource<T>(
                    openStream,
                    metadata.Item,
                    metadata.Batch,
                    validatedOptions,
                    loggerFactory?.CreateLogger<JsonFileSource<T>>())));
    }

    /// <summary>Creates a lazy, per-run JSON file source component.</summary>
    public static PipelineComponent<IPipelineSource<T>> FileSource<T>(
        string path,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> batchTypeInfo,
        JsonFileSourceOptions options,
        ILoggerFactory? loggerFactory = null)
    {
        var validatedPath = ValidatePath(path);
        var validatedOptions = JsonInputOptionsValidator.Validate(options, loggerFactory is not null);
        var metadata = JsonMetadataSnapshot.ForFile(itemTypeInfo, batchTypeInfo, validatedOptions.MaxDepth);

        return PipelineComponent.RuntimeOwned<IPipelineSource<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<T>>(
                new JsonFileSource<T>(
                    validatedPath,
                    metadata.Item,
                    metadata.Batch,
                    validatedOptions,
                    loggerFactory?.CreateLogger<JsonFileSource<T>>())));
    }

    /// <summary>Writes one compact UTF-8 JSON value per line to a fresh owned stream.</summary>
    /// <remarks>Each record is flushed before success. A failed write may leave partial output.</remarks>
    public static PipelineComponent<IPipelineSink<T>> NdjsonStreamSink<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<T> itemTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var metadata = JsonMetadataSnapshot.ForValue(itemTypeInfo);
        return PipelineComponent.RuntimeOwned<IPipelineSink<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSink<T>>(new NdjsonStreamSink<T>(openStream, metadata)));
    }

    /// <summary>Creates a lazy, per-run JSON file sink component.</summary>
    public static PipelineComponent<IPipelineSink<T>> FileSink<T>(
        string path,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> batchTypeInfo,
        JsonFileSinkOptions options)
    {
        var validatedPath = ValidatePath(path);
        var validatedOptions = JsonInputOptionsValidator.Validate(options);
        var metadata = JsonMetadataSnapshot.ForFile(itemTypeInfo, batchTypeInfo);

        return PipelineComponent.RuntimeOwned<IPipelineSink<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSink<T>>(
                new JsonFileSink<T>(
                    validatedPath,
                    metadata.Item,
                    metadata.Batch,
                    validatedOptions)));
    }

    /// <summary>Creates a lazy, per-run JSON transform component.</summary>
    public static PipelineComponent<IPipelineTransformer<TInput, TOutput>> Transform<TInput, TOutput>(
        JsonTypeInfo<TInput> inputTypeInfo,
        JsonTypeInfo<TOutput> outputTypeInfo)
    {
        var inputMetadata = JsonMetadataSnapshot.ForValue(inputTypeInfo);
        var outputMetadata = JsonMetadataSnapshot.ForValue(outputTypeInfo);

        return PipelineComponent.RuntimeOwned<IPipelineTransformer<TInput, TOutput>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<TInput, TOutput>>(
                new JsonTransform<TInput, TOutput>(inputMetadata, outputMetadata)));
    }

    /// <summary>Replays dead-letter envelopes from an owned, forward-only NDJSON stream.</summary>
    /// <remarks>Return a fresh readable input per enumeration. Specify <see cref="JsonFileFormat.Ndjson"/>.
    /// The replay source restores the original correlation, metadata and failure time.
    /// It disposes the stream on completion, failure, cancellation or early exit.</remarks>
    public static PipelineComponent<IPipelineSource<T>> DeadLetterStreamSource<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<DeadLetterEnvelope<T>> envelopeTypeInfo,
        DeadLetterSourceOptions options,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var validatedOptions = JsonInputOptionsValidator.Validate(options, loggerFactory is not null);
        if (validatedOptions.Format != JsonFileFormat.Ndjson)
            throw new ArgumentException("Specify Ndjson for dead-letter stream replay.", nameof(options));
        var metadata = JsonMetadataSnapshot.ForDeadLetterEnvelope(envelopeTypeInfo, validatedOptions.MaxDepth);
        return PipelineComponent.RuntimeOwned<IPipelineSource<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<T>>(
                new DeadLetterSource<T>(openStream, metadata, validatedOptions,
                    loggerFactory?.CreateLogger<DeadLetterSource<T>>())));
    }

    /// <summary>Creates a lazy, per-run dead-letter JSON source component.</summary>
    public static PipelineComponent<IPipelineSource<T>> DeadLetterSource<T>(
        string path,
        JsonTypeInfo<DeadLetterEnvelope<T>> envelopeTypeInfo,
        DeadLetterSourceOptions options,
        ILoggerFactory? loggerFactory = null)
    {
        var validatedPath = ValidatePath(path);
        var validatedOptions = JsonInputOptionsValidator.Validate(options, loggerFactory is not null);
        var metadata = JsonMetadataSnapshot.ForDeadLetterEnvelope(
            envelopeTypeInfo,
            validatedOptions.MaxDepth);

        return PipelineComponent.RuntimeOwned<IPipelineSource<T>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<T>>(
                loggerFactory is null
                    ? new DeadLetterSource<T>(validatedPath, metadata, validatedOptions)
                    : new DeadLetterSource<T>(
                        validatedPath,
                        metadata,
                        validatedOptions,
                        loggerFactory.CreateLogger<DeadLetterSource<T>>())));
    }

    /// <summary>Writes prepared dead-letter envelopes to a fresh, owned NDJSON destination.</summary>
    /// <remarks>Each record is flushed once. An interrupted write can leave a partial record.
    /// No append probing, redaction or hidden retries are performed. Redact envelopes before writing.</remarks>
    public static PipelineComponent<IPipelineSink<DeadLetterEnvelope<T>>> DeadLetterStreamSink<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<DeadLetterEnvelope<T>> envelopeTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var metadata = JsonMetadataSnapshot.ForDeadLetterEnvelope(envelopeTypeInfo);
        return PipelineComponent.RuntimeOwned<IPipelineSink<DeadLetterEnvelope<T>>>(
            (_, _) => ValueTask.FromResult<IPipelineSink<DeadLetterEnvelope<T>>>(
                new NdjsonStreamSink<DeadLetterEnvelope<T>>(openStream, metadata,
                    static envelope => envelope is not null && envelope.OriginalPayload is not null)));
    }

    /// <summary>Creates a lazy, per-run dead-letter JSON sink component.</summary>
    public static PipelineComponent<IPipelineSink<DeadLetterEnvelope<T>>> DeadLetterSink<T>(
        string path,
        JsonTypeInfo<DeadLetterEnvelope<T>> envelopeTypeInfo,
        DeadLetterSinkOptions options,
        ILoggerFactory? loggerFactory = null)
    {
        var validatedPath = ValidatePath(path);
        var validatedOptions = JsonInputOptionsValidator.Validate(options, loggerFactory is not null);
        var metadata = JsonMetadataSnapshot.ForDeadLetterEnvelope(envelopeTypeInfo);

        return PipelineComponent.RuntimeOwned<IPipelineSink<DeadLetterEnvelope<T>>>(
            (_, _) => ValueTask.FromResult<IPipelineSink<DeadLetterEnvelope<T>>>(
                new DeadLetterSink<T>(
                    validatedPath,
                    new JsonLinesDeadLetterSerializer<T>(metadata),
                    validatedOptions,
                    loggerFactory?.CreateLogger<DeadLetterSink<T>>(),
                    stream: null)));
    }

    private static string ValidatePath(string? path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path cannot be empty or whitespace.", nameof(path));
        return path;
    }
}
