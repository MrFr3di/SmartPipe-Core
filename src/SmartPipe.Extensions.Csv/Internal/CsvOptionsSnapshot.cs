using System.Globalization;
using System.Text;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv;
using SmartPipe.Shared;

namespace SmartPipe.Extensions.Csv.Internal;

internal sealed record CsvSourceOptionsSnapshot(
    char Delimiter,
    char Quote,
    CultureInfo Culture,
    Encoding Encoding,
    bool DetectEncodingFromByteOrderMarks,
    bool HasHeaderRecord,
    CsvInvalidRecordBehavior InvalidRecordBehavior,
    CsvMissingFieldBehavior MissingFieldBehavior,
    CsvHeaderValidationBehavior HeaderValidationBehavior,
    bool DetectColumnCountChanges,
    bool IgnoreBlankLines,
    int MaxRecordSizeCharacters,
    int MaxFieldSizeCharacters,
    int MaxColumnCount,
    int BufferSize,
    long? MaxInvalidRecords,
    double? MaxInvalidRatio,
    Action<InvalidRecordInfo>? OnInvalidRecord)
{
    public static CsvSourceOptionsSnapshot Create(CsvSourceOptions? options, bool loggerAvailable)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateCommon(
            options.Delimiter,
            options.Quote,
            options.Culture,
            options.Encoding,
            options.MaxRecordSizeCharacters,
            options.MaxFieldSizeCharacters,
            options.MaxColumnCount,
            options.BufferSize);
        ValidateEnum(options.InvalidRecordBehavior, nameof(options.InvalidRecordBehavior), nameof(options));
        ValidateEnum(options.MissingFieldBehavior, nameof(options.MissingFieldBehavior), nameof(options));
        ValidateEnum(options.HeaderValidationBehavior, nameof(options.HeaderValidationBehavior), nameof(options));
        InvalidRecordTracker.Validate(options.InvalidRecordBehavior == CsvInvalidRecordBehavior.SkipAndLog,
            options.MaxInvalidRecords, options.MaxInvalidRatio, options.OnInvalidRecord);
        if (options.InvalidRecordBehavior == CsvInvalidRecordBehavior.SkipAndLog && !loggerAvailable)
            throw new ArgumentException(
                "SkipAndLog requires a borrowed ILoggerFactory.",
                nameof(loggerAvailable));

        return new(
            options.Delimiter,
            options.Quote,
            CloneCulture(options.Culture),
            CloneEncoding(options.Encoding),
            options.DetectEncodingFromByteOrderMarks,
            options.HasHeaderRecord,
            options.InvalidRecordBehavior,
            options.MissingFieldBehavior,
            options.HeaderValidationBehavior,
            options.DetectColumnCountChanges,
            options.IgnoreBlankLines,
            options.MaxRecordSizeCharacters,
            options.MaxFieldSizeCharacters,
            options.MaxColumnCount,
            options.BufferSize,
            options.MaxInvalidRecords,
            options.MaxInvalidRatio,
            options.OnInvalidRecord);
    }

    private static void ValidateCommon(
        char delimiter,
        char quote,
        CultureInfo? culture,
        Encoding? encoding,
        int maxRecordSizeCharacters,
        int maxFieldSizeCharacters,
        int maxColumnCount,
        int bufferSize)
    {
        if (delimiter == quote || delimiter is '\r' or '\n' or '\0' || quote is '\r' or '\n' or '\0')
            throw new ArgumentException("CSV delimiter and quote must be distinct printable characters.");
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(encoding);
        if (maxRecordSizeCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecordSizeCharacters));
        if (maxFieldSizeCharacters <= 0 || maxFieldSizeCharacters > maxRecordSizeCharacters)
            throw new ArgumentOutOfRangeException(nameof(maxFieldSizeCharacters));
        if (maxColumnCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxColumnCount));
        if (bufferSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(bufferSize));
    }

    private static void ValidateEnum<TEnum>(TEnum value, string memberName, string parameterName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(parameterName, value, $"{memberName} is not defined.");
    }

    internal static CultureInfo CloneCulture(CultureInfo culture)
    {
        var clone = (CultureInfo)culture.Clone();
        return CultureInfo.ReadOnly(clone);
    }

    internal static void ValidateForSink(
        char delimiter,
        char quote,
        CultureInfo? culture,
        Encoding? encoding,
        int maxRecordSizeCharacters,
        int bufferSize)
    {
        if (delimiter == quote || delimiter is '\r' or '\n' or '\0' || quote is '\r' or '\n' or '\0')
            throw new ArgumentException("CSV delimiter and quote must be distinct printable characters.");
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(encoding);
        if (maxRecordSizeCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRecordSizeCharacters));
        if (bufferSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(bufferSize));
    }

    internal static Encoding CloneEncoding(Encoding encoding)
    {
        var clone = (Encoding)encoding.Clone();
        try
        {
            clone.EncoderFallback = EncoderFallback.ExceptionFallback;
            clone.DecoderFallback = DecoderFallback.ExceptionFallback;
            return clone;
        }
        catch (InvalidOperationException exception)
        {
            throw new ArgumentException("The configured CSV encoding cannot use strict exception fallbacks.", nameof(encoding), exception);
        }
    }
}

internal sealed record CsvSinkOptionsSnapshot(
    char Delimiter,
    char Quote,
    CultureInfo Culture,
    Encoding Encoding,
    bool EmitByteOrderMark,
    bool HasHeaderRecord,
    CsvFileOpenMode OpenMode,
    bool ValidateExistingHeaderOnAppend,
    bool WriteHeaderWhenFileIsEmpty,
    string NewLine,
    int MaxRecordSizeCharacters,
    int FlushEveryRecords,
    CsvFormulaInjectionMode FormulaInjectionMode,
    int BufferSize)
{
    public static CsvSinkOptionsSnapshot Create(CsvSinkOptions? options)
    {
        ArgumentNullException.ThrowIfNull(options);
        CsvSourceOptionsSnapshot.ValidateForSink(
            options.Delimiter,
            options.Quote,
            options.Culture,
            options.Encoding,
            options.MaxRecordSizeCharacters,
            options.BufferSize);
        if (!Enum.IsDefined(options.OpenMode))
            throw new ArgumentOutOfRangeException(nameof(options), options.OpenMode, "OpenMode is not defined.");
        if (!Enum.IsDefined(options.FormulaInjectionMode))
            throw new ArgumentOutOfRangeException(nameof(options), options.FormulaInjectionMode, "FormulaInjectionMode is not defined.");
        if (options.NewLine is null)
            throw new ArgumentException("NewLine must not be null.", nameof(options));
        if (options.NewLine is not ("\r\n" or "\n" or "\r"))
            throw new ArgumentException("NewLine must be CRLF, LF, or CR.", nameof(options));
        if (options.FlushEveryRecords <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.FlushEveryRecords, "FlushEveryRecords must be positive.");

        return new(
            options.Delimiter,
            options.Quote,
            CsvSourceOptionsSnapshot.CloneCulture(options.Culture),
            CsvSourceOptionsSnapshot.CloneEncoding(options.Encoding),
            options.EmitByteOrderMark,
            options.HasHeaderRecord,
            options.OpenMode,
            options.ValidateExistingHeaderOnAppend,
            options.WriteHeaderWhenFileIsEmpty,
            options.NewLine,
            options.MaxRecordSizeCharacters,
            options.FlushEveryRecords,
            options.FormulaInjectionMode,
            options.BufferSize);
    }
}
