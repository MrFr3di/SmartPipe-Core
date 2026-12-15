#nullable enable

namespace SmartPipe.Core;

internal readonly record struct EnvelopeProcessingOutcome(FailureAction? FailureAction, bool Failed);
