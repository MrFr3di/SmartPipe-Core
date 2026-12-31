#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SmartPipe.Extensions.Http;
using SmartPipe.Extensions.Json;
using SmartPipe.Shared;
using SmartPipe.Shared.JsonFraming;

namespace SmartPipe.Extensions.Http.Json;

/// <summary>Creates bounded streaming readers for JSON HTTP responses.</summary>
public static class HttpJsonResponseReaders
{
    /// <summary>Creates a reader for a root JSON array.</summary>
    /// <typeparam name="T">The array item type.</typeparam>
    /// <param name="itemTypeInfo">Source-generated metadata for each item.</param>
    /// <param name="options">The array size, depth, and null-item policies.</param>
    /// <returns>A reader that streams complete array items.</returns>
    public static HttpResponseReader<T> JsonArray<T>(
        JsonTypeInfo<T> itemTypeInfo,
        HttpJsonArrayOptions? options = null)
    {
        var snapshot = HttpJsonOptionsSnapshotFactory.Create(options);
        var frozenTypeInfo = JsonMetadataSnapshot.ForValue(itemTypeInfo, snapshot.MaxDepth);
        if (GetOptionalMetadata(frozenTypeInfo, snapshot.NullItemPolicy) is { } optional)
            return (response, token) => ValuesOnly(ReadArrayAsync(GetContent(response), optional, snapshot, token));

        return (response, cancellationToken) => ReadArrayAsync(
            GetContent(response),
            frozenTypeInfo,
            snapshot,
            cancellationToken);
    }

    /// <summary>Creates a reader for newline-delimited JSON records.</summary>
    /// <typeparam name="T">The record type.</typeparam>
    /// <param name="itemTypeInfo">Source-generated metadata for each record.</param>
    /// <param name="options">The record, total-size, depth, and null policies.</param>
    /// <returns>A reader that streams complete records.</returns>
    public static HttpResponseReader<T> Ndjson<T>(
        JsonTypeInfo<T> itemTypeInfo,
        HttpNdjsonOptions? options = null)
    {
        var snapshot = HttpJsonOptionsSnapshotFactory.Create(options);
        var frozenTypeInfo = JsonMetadataSnapshot.ForValue(itemTypeInfo, snapshot.MaxDepth);
        if (GetOptionalMetadata(frozenTypeInfo, snapshot.NullItemPolicy) is { } optional)
            return (response, token) => ValuesOnly(ReadNdjsonAsync(GetContent(response), optional, snapshot, token));

        return (response, cancellationToken) => ReadNdjsonAsync(
            GetContent(response),
            frozenTypeInfo,
            snapshot,
            cancellationToken);
    }

    /// <summary>Validates the response eagerly so argument failures surface when the reader is invoked.</summary>
    private static HttpContent GetContent(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Content;
    }

    private static async IAsyncEnumerable<T> ReadArrayAsync<T>(
        HttpContent content,
        JsonTypeInfo<T> itemTypeInfo,
        HttpJsonArrayOptionsSnapshot options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limitedBody = new UnframedInputLimitStream(body, options.MaxUnframedBytes, CreateLimitException, countInitialPosition: false);
        using var arrayBody = new HttpJsonArrayReadStream(limitedBody, itemTypeInfo.Options.ReadCommentHandling);

        await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable(
            arrayBody,
            itemTypeInfo,
            cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsSkippedNull(item, options.NullItemPolicy, "The HTTP JSON array contains a null item."))
                continue;

            yield return item;
        }
    }

    private static async IAsyncEnumerable<T> ReadNdjsonAsync<T>(
        HttpContent content,
        JsonTypeInfo<T> itemTypeInfo,
        HttpNdjsonOptionsSnapshot options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limitedBody = new UnframedInputLimitStream(body, options.MaxUnframedBytes, CreateLimitException, countInitialPosition: false);

        await foreach (var record in Utf8LineRecordReader.ReadAsync(
            limitedBody,
            options.MaxRecordSizeBytes,
            cancellationToken,
            options.OversizeRecordPolicy == HttpJsonOversizeRecordPolicy.Throw ? CreateRecordLimitException : null).ConfigureAwait(false))
        {
            if (record.TooLarge)
            {
                if (options.OversizeRecordPolicy == HttpJsonOversizeRecordPolicy.Throw)
                    throw CreateRecordLimitException();
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var item = JsonSerializer.Deserialize(record.Bytes, itemTypeInfo);
            cancellationToken.ThrowIfCancellationRequested();
            if (IsSkippedNull(item, options.NullItemPolicy, "The HTTP NDJSON response contains a null item."))
                continue;

            yield return item;
        }
    }

    // A non-nullable converter or a converter handling null itself can throw or
    // substitute a value before the normal post-deserialization null check.
    private static JsonTypeInfo<OptionalItem<T>>? GetOptionalMetadata<T>(
        JsonTypeInfo<T> metadata, HttpJsonNullItemPolicy policy)
    {
        if (default(T) is null && metadata.Converter is not JsonConverter<T> { HandleNull: true })
            return null;

        return JsonMetadataServices.CreateValueInfo<OptionalItem<T>>(
            metadata.Options, new OptionalItemConverter<T>(metadata, policy));
    }

    private readonly record struct OptionalItem<T>(bool HasValue, T? Value);

    private sealed class OptionalItemConverter<T>(JsonTypeInfo<T> metadata, HttpJsonNullItemPolicy policy)
        : JsonConverter<OptionalItem<T>>
    {
        public override bool HandleNull => true;

        public override OptionalItem<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Null)
            {
                var value = JsonSerializer.Deserialize(ref reader, metadata);
                if (value is not null)
                    return new(true, value);
            }
            // The async array reader can materialize several items per read. Enforce
            // Throw here, before invoking a converter for the next buffered item.
            if (policy == HttpJsonNullItemPolicy.Throw)
                throw new JsonException("The HTTP JSON response contains a null item.");
            return default;
        }

        public override void Write(Utf8JsonWriter writer, OptionalItem<T> value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private static async IAsyncEnumerable<T> ValuesOnly<T>(
        IAsyncEnumerable<OptionalItem<T>> items,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (item.HasValue)
                yield return item.Value!;
        }
    }

    /// <summary>Applies the null-item policy at a complete item boundary.</summary>
    /// <returns><see langword="true"/> when the item is null and must be skipped.</returns>
    private static bool IsSkippedNull<T>([NotNullWhen(false)] T? item, HttpJsonNullItemPolicy policy, string message)
    {
        if (item is not null)
            return false;
        if (policy == HttpJsonNullItemPolicy.Throw)
            throw new JsonException(message);
        return true;
    }

    private static JsonException CreateRecordLimitException() =>
        new("An HTTP NDJSON record exceeds the configured record-size limit.");

    private static JsonException CreateLimitException(long maximumBytes) =>
        new($"The HTTP JSON response body exceeds the configured {maximumBytes}-byte limit.");
}
