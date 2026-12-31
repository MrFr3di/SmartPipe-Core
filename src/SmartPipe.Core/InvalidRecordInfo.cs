namespace SmartPipe.Core;

/// <summary>A bounded, payload-free reason for an input record rejection.</summary>
public enum InvalidRecordReason
{
    /// <summary>A configured size, field or column limit was exceeded.</summary>
    Limit,
    /// <summary>The independently framed record could not be read or deserialized.</summary>
    InvalidFormat,
    /// <summary>The record could not be mapped to the requested row type.</summary>
    Mapping,
    /// <summary>The record or one of its items was null.</summary>
    NullValue
}

/// <summary>Describes a rejected logical record without disclosing input data or exception text.</summary>
/// <param name="RecordIndex">One-based ordinal in the source, including a CSV header when present.</param>
/// <param name="DataRecordCount">Data records examined so far, excluding the CSV header.</param>
/// <param name="InvalidRecordCount">Distinct rejected records so far, including this one.</param>
/// <param name="Reason">First observed reason for this record.</param>
public readonly record struct InvalidRecordInfo(
    long RecordIndex, long DataRecordCount, long InvalidRecordCount, InvalidRecordReason Reason);
