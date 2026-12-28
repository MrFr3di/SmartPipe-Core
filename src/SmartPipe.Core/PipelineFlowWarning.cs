namespace SmartPipe.Core;

/// <summary>A configuration risk identified before pipeline activation.</summary>
/// <remarks>Use the stable code for automation. Message wording may change.</remarks>
public sealed class PipelineFlowWarning
{
    private PipelineFlowWarning(string code, string message) => (Code, Message) = (code, message);

    /// <summary>Gets the stable warning identifier.</summary>
    public string Code { get; }

    /// <summary>Gets a description and a suggested action, without application data.</summary>
    public string Message { get; }

    internal static readonly PipelineFlowWarning UnreadOutput = new("SPF001",
        "A full output channel can stall completion. Read results during execution or explicitly suppress all outputs.");

    internal static readonly PipelineFlowWarning LossyInput = new("SPF002",
        "A full input channel can drop items before processing. Use Wait for InputFullMode to apply backpressure.");

    internal static readonly PipelineFlowWarning LossyOutput = new("SPF003",
        "A full output channel can drop results even after a sink write. Use Wait for OutputFullMode and read results during execution.");

    internal static readonly PipelineFlowWarning SuppressedSuccess = new("SPF004",
        "Successful results have no sink and are suppressed. Attach a sink or use EmitAll and read results during execution.");

    internal static readonly PipelineFlowWarning LossyObserver = new("SPF005",
        "Best-effort observer delivery can drop events even in Wait mode. Use BufferedReliable if every accepted event must be flushed.");

    internal static readonly PipelineFlowWarning IgnoredObserverFailure = new("SPF006",
        "Ignore overrides a critical observer or fault policy. Select UseRegistrationPolicy to honor the observer registration.");

    internal static readonly PipelineFlowWarning SerializedSink = new("SPF007",
        "Workers share a serialized sink. Measure write latency before increasing worker concurrency.");

    internal static readonly PipelineFlowWarning Unordered = new("SPF008",
        "Parallel workers can reorder results. Use one worker when source order is required.");

    internal static readonly PipelineFlowWarning RetryBlocked = new("SPF010",
        "A retry cannot fit within the stage deadline. Review retry delays and attempt timeouts.");
}
