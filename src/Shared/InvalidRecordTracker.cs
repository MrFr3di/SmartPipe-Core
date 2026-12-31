using SmartPipe.Core;

namespace SmartPipe.Shared;

// One tracker per enumeration. Multiple rejected items in the same JSON array
// consume only one record from the limit.
internal sealed class InvalidRecordTracker(
    long? maxInvalidRecords, double? maxInvalidRatio, Action<InvalidRecordInfo>? onInvalidRecord)
{
    private long _lastIndex;
    private long _count;

    internal static void Validate(bool canSkip, long? maxInvalidRecords, double? maxInvalidRatio,
        Action<InvalidRecordInfo>? onInvalidRecord)
    {
        if (maxInvalidRecords < 0)
            throw new ArgumentOutOfRangeException(nameof(maxInvalidRecords));
        if (maxInvalidRatio is { } ratio && (!double.IsFinite(ratio) || ratio < 0 || ratio > 1))
            throw new ArgumentOutOfRangeException(nameof(maxInvalidRatio));
        if (!canSkip && (maxInvalidRecords.HasValue || maxInvalidRatio.HasValue || onInvalidRecord is not null))
            throw new ArgumentException("Recovery limits and callbacks require SkipAndLog.");
    }

    internal void Reject(long index, InvalidRecordReason reason, bool hasHeader = false)
    {
        if (_lastIndex == index)
            return;

        _lastIndex = index;
        var examined = hasHeader ? index - 1 : index;
        var count = checked(++_count);
        onInvalidRecord?.Invoke(new InvalidRecordInfo(index, examined, count, reason));
        if (count > maxInvalidRecords || (maxInvalidRatio.HasValue && (double)count / examined > maxInvalidRatio.Value))
            throw new InvalidDataException($"Invalid record limit exceeded at record {index} ({count} of {examined} data records).");
    }
}
