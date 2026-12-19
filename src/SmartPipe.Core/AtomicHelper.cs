#nullable enable
namespace SmartPipe.Core;

/// <summary>
/// Provides atomic operations for double values using compare-exchange loops.
/// </summary>
internal static class AtomicHelper
{
    // CompareExchange compares the bit patterns, including the NaN payload and sign of zero.
    internal static bool TryExchange(ref double location, double updated, double expected) =>
        BitConverter.DoubleToInt64Bits(Interlocked.CompareExchange(ref location, updated, expected))
        == BitConverter.DoubleToInt64Bits(expected);

    /// <summary>
    /// Atomically updates a double value by applying a transformation function.
    /// </summary>
    /// <param name="location">Reference to the value to update.</param>
    /// <param name="update">Function that computes the new value from the current value.</param>
    public static void CompareExchangeLoop(ref double location, Func<double, double> update)
    {
        double current,
            updated;
        do
        {
            current = Volatile.Read(ref location);
            updated = update(current);
        } while (!TryExchange(ref location, updated, current));
    }
}
