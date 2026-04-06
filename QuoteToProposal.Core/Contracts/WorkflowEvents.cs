namespace QuoteToProposal.Core.Contracts;

public sealed record WorkflowEvent(
    string RunId,
    string EventType,
    string Message,
    object? Data,
    DateTimeOffset AtUtc);
