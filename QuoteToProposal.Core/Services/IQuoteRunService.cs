using QuoteToProposal.Core.Contracts;

namespace QuoteToProposal.Core.Services;

public interface IQuoteRunService
{
    Task<StartRunResult> StartAsync(QuoteRequest request, CancellationToken cancellationToken = default);
    IAsyncEnumerable<WorkflowEvent> StreamEventsAsync(string runId, CancellationToken cancellationToken = default);
    Task<SubmitResponseResult> SubmitResponseAsync(string runId, RunResponse response, CancellationToken cancellationToken = default);
    bool RunExists(string runId);
}
