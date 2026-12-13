#nullable enable

namespace SmartPipe.Core;

// Immutable configuration only. A reusable definition shares its caller-owned
// estimator delegate; each activation gets a distinct queue and weight counter.
// The estimator must be synchronous, deterministic and safe for concurrent runs.
internal abstract class InputWeightBudget
{
    protected InputWeightBudget(long limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        Limit = limit;
    }

    public long Limit { get; }
}

internal sealed class InputWeightBudget<T> : InputWeightBudget
{
    public InputWeightBudget(long limit, Func<T, long> estimate) : base(limit)
    {
        Estimate = estimate ?? throw new ArgumentNullException(nameof(estimate));
    }

    public Func<T, long> Estimate { get; }
}
