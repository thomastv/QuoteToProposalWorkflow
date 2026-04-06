using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using QuoteToProposal.Core.Contracts;

namespace QuoteToProposal.Core.Services;

public sealed class InMemoryQuoteRunService : IQuoteRunService
{
    private static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromHours(4);

    private readonly ConcurrentDictionary<string, RunState> _runs = new();
    private readonly ConcurrentDictionary<string, string> _idempotencyToRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _artifactRoot;

    public InMemoryQuoteRunService(string artifactRoot)
    {
        _artifactRoot = artifactRoot;
    }

    public bool RunExists(string runId) => _runs.ContainsKey(runId);

    public async Task<StartRunResult> StartAsync(QuoteRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) &&
            _idempotencyToRun.TryGetValue(request.IdempotencyKey, out string? existingRunId))
        {
            return new StartRunResult(existingRunId, true);
        }

        string runId = Guid.NewGuid().ToString("N");
        RunState state = BuildInitialState(runId, request);

        if (!_runs.TryAdd(runId, state))
        {
            throw new InvalidOperationException("Failed to register run.");
        }

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            _idempotencyToRun.TryAdd(request.IdempotencyKey, runId);
        }

        await EmitAsync(state, "RunStarted", "Quote run accepted and workflow started.", new { runId }, cancellationToken);
        await EmitNodeLifecycleAsync(state, "IntakeExecutor", "Request normalized and opportunity opened.", cancellationToken);
        await EmitNodeLifecycleAsync(state, "QualificationAgent", "Lead qualification completed.", cancellationToken);
        await EmitNodeLifecycleAsync(state, "RequirementsStructuringAgent", "Requirements structured from lead text.", cancellationToken);
        await EmitNodeLifecycleAsync(state, "PricingExecutor", "Pricing computed with policy decision.", cancellationToken);
        await EmitNodeLifecycleAsync(state, "ComplianceAgent", "Compliance checks completed.", cancellationToken);

        await EmitAsync(state, "QualificationResult", "Qualification output available.", state.Qualification, cancellationToken);
        await EmitAsync(state, "RequirementsSpec", "Requirements output available.", state.Requirements, cancellationToken);
        await EmitAsync(state, "PricingResult", "Pricing output available.", state.Pricing, cancellationToken);
        await EmitAsync(state, "ComplianceResult", "Compliance output available.", state.Compliance, cancellationToken);

        await RouteToNextPendingApprovalAsync(state, cancellationToken);

        return new StartRunResult(runId, false);
    }

    public async IAsyncEnumerable<WorkflowEvent> StreamEventsAsync(
        string runId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out RunState? state))
        {
            yield break;
        }

        Channel<WorkflowEvent> subscriber = Channel.CreateUnbounded<WorkflowEvent>();

        lock (state.Sync)
        {
            foreach (WorkflowEvent evt in state.History)
            {
                subscriber.Writer.TryWrite(evt);
            }

            state.Subscribers.Add(subscriber);
        }

        try
        {
            await foreach (WorkflowEvent evt in subscriber.Reader.ReadAllAsync(cancellationToken))
            {
                yield return evt;
            }
        }
        finally
        {
            lock (state.Sync)
            {
                state.Subscribers.Remove(subscriber);
            }
        }
    }

    public async Task<SubmitResponseResult> SubmitResponseAsync(
        string runId,
        RunResponse response,
        CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out RunState? state))
        {
            return new SubmitResponseResult(false, "Run not found.");
        }

        if (!state.PendingApprovals.TryGetValue(response.ApprovalRequestId, out ApprovalRequest? request))
        {
            return new SubmitResponseResult(false, "Approval request not found.");
        }

        if (request.ApprovalType != response.ApprovalType)
        {
            return new SubmitResponseResult(false, "Approval type mismatch.");
        }

        state.PendingApprovals.TryRemove(response.ApprovalRequestId, out _);
        state.AuditTrail.Add(new AuditEntry(
            DateTimeOffset.UtcNow,
            response.ApprovedBy,
            "ApprovalResponse",
            $"{response.ApprovalType}: {response.Decision}. {response.Comments}"));

        await EmitAsync(state, "ApprovalResponseReceived", "Approval response submitted.", response, cancellationToken);

        switch (response.ApprovalType)
        {
            case ApprovalType.Discount:
                if (response.Decision != ApprovalDecision.Approved)
                {
                    await TerminateAsync(state, "Discount approval rejected. Run terminated.", cancellationToken);
                    return new SubmitResponseResult(true, "Run terminated due to rejected discount approval.");
                }

                state.Approvals.DiscountApproved = true;
                await RouteToNextPendingApprovalAsync(state, cancellationToken);
                return new SubmitResponseResult(true, "Discount approval accepted.");

            case ApprovalType.Compliance:
                if (response.Decision != ApprovalDecision.Approved)
                {
                    await TerminateAsync(state, "Compliance approval rejected. Run terminated.", cancellationToken);
                    return new SubmitResponseResult(true, "Run terminated due to rejected compliance approval.");
                }

                state.Approvals.ComplianceApproved = true;
                await RouteToNextPendingApprovalAsync(state, cancellationToken);
                return new SubmitResponseResult(true, "Compliance approval accepted.");

            case ApprovalType.Architecture:
                if (response.Decision == ApprovalDecision.Rejected)
                {
                    await EmitAsync(
                        state,
                        "ArchitectureRejected",
                        "Architecture rejected. Looping back to requirements/pricing with reviewer feedback.",
                        new { response.Comments },
                        cancellationToken);

                    await EmitNodeLifecycleAsync(state, "RequirementsStructuringAgent", "Requirements restructured with reviewer feedback.", cancellationToken);
                    await EmitNodeLifecycleAsync(state, "PricingExecutor", "Pricing recalculated after architecture feedback.", cancellationToken);
                    await IssueApprovalAsync(
                        state,
                        ApprovalType.Architecture,
                        "Architecture review required",
                        "Please approve architecture before draft generation.",
                        BuildArchitecturePayload(state),
                        cancellationToken);

                    return new SubmitResponseResult(true, "Architecture rejection handled and re-review requested.");
                }

                if (response.Decision == ApprovalDecision.RequestChanges)
                {
                    await EmitAsync(
                        state,
                        "ArchitectureChangesRequested",
                        "Architecture change request received. Re-issuing architecture approval.",
                        new { response.Comments },
                        cancellationToken);

                    await IssueApprovalAsync(
                        state,
                        ApprovalType.Architecture,
                        "Architecture review required",
                        "Please review updated architecture notes.",
                        BuildArchitecturePayload(state),
                        cancellationToken);

                    return new SubmitResponseResult(true, "Architecture change request handled.");
                }

                state.Approvals.ArchitectureApproved = true;
                await BuildDraftAndReviewAsync(state, cancellationToken);
                await IssueApprovalAsync(
                    state,
                    ApprovalType.Send,
                    "Send proposal approval",
                    "Approve publishing/sending the generated proposal package.",
                    BuildSendPayload(state),
                    cancellationToken);

                return new SubmitResponseResult(true, "Architecture approval accepted.");

            case ApprovalType.Send:
                if (response.Decision != ApprovalDecision.Approved)
                {
                    await TerminateAsync(state, "Send approval rejected. Run terminated.", cancellationToken);
                    return new SubmitResponseResult(true, "Run terminated due to rejected send approval.");
                }

                state.Approvals.SendApproved = true;
                ProposalPackage proposalPackage = await PublishAsync(state, cancellationToken);
                await EmitAsync(state, "RunCompleted", "Proposal package completed.", proposalPackage, cancellationToken);
                CompleteSubscribers(state);
                return new SubmitResponseResult(true, "Proposal published.");

            default:
                return new SubmitResponseResult(false, "Unsupported approval type.");
        }
    }

    private static RunState BuildInitialState(string runId, QuoteRequest request)
    {
        decimal subtotal = request.LineItems.Sum(x => x.Quantity * 100m);
        decimal discountAmount = Math.Round(subtotal * request.TargetDiscount, 2, MidpointRounding.AwayFromZero);
        decimal total = subtotal - discountAmount;

        bool needsDiscountApproval = request.TargetDiscount > 0.15m;

        var pricing = new PricingResult(
            request.LineItems.Select(x => new PriceLine(x.Sku, x.ProductName, x.Quantity, 100m, x.Quantity * 100m)).ToList(),
            subtotal,
            request.TargetDiscount,
            discountAmount,
            total,
            new DiscountPolicyDecision(
                needsDiscountApproval,
                0.15m,
                needsDiscountApproval ? "Requested discount exceeds auto-approval policy." : "Within auto-approval policy."),
            new[] { "Mock unit price is fixed at 100 per unit in MVP." });

        bool highRiskRegion = request.Region.Contains("regulated", StringComparison.OrdinalIgnoreCase) ||
                              request.Region.Contains("health", StringComparison.OrdinalIgnoreCase);

        var compliance = new ComplianceResult(
            highRiskRegion ? ComplianceRiskLevel.High : ComplianceRiskLevel.Low,
            highRiskRegion
                ? new[] { "Regional compliance appendix", "Industry-specific disclaimer" }
                : new[] { "Standard terms and conditions" },
            highRiskRegion ? new[] { "Regulated-region review required" } : Array.Empty<string>(),
            highRiskRegion);

        var qualification = new QualificationResult(
            IsIcpFit: true,
            MissingCriticalInfo: string.IsNullOrWhiteSpace(request.Customer.ContactEmail),
            Risks: highRiskRegion ? new[] { "Regulated customer profile" } : Array.Empty<string>(),
            RecommendedQuestions: new[] { "Confirm deployment timeline", "Confirm procurement process" },
            Summary: $"Lead {request.LeadId} qualified for proposal pipeline.");

        RequirementsSpec requirements = BuildRequirementsSpec(request.RequirementsText);
        return new RunState(runId, request, qualification, requirements, pricing, compliance);
    }

    private static RequirementsSpec BuildRequirementsSpec(string text)
    {
        string[] lines = text.Split(
            new[] { '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        List<string> must = lines.Where(x => x.Contains("must", StringComparison.OrdinalIgnoreCase)).ToList();
        List<string> constraints = lines.Where(x => x.Contains("constraint", StringComparison.OrdinalIgnoreCase)).ToList();

        if (must.Count == 0)
        {
            must.Add("Proposal must include itemized pricing and implementation assumptions.");
        }

        return new RequirementsSpec(must, new[] { "Executive summary", "Implementation timeline" }, constraints);
    }

    private async Task RouteToNextPendingApprovalAsync(RunState state, CancellationToken cancellationToken)
    {
        if (state.Qualification.MissingCriticalInfo)
        {
            await TerminateAsync(state, "Qualification found missing critical info. Manual enrichment required.", cancellationToken);
            return;
        }

        if (!state.Approvals.DiscountApproved && state.Pricing.PolicyDecision.NeedsApproval)
        {
            await IssueApprovalAsync(
                state,
                ApprovalType.Discount,
                "Discount approval required",
                "Requested discount exceeds policy threshold.",
                state.Pricing,
                cancellationToken);

            return;
        }

        if (!state.Approvals.ComplianceApproved && state.Compliance.RequiresApproval)
        {
            await IssueApprovalAsync(
                state,
                ApprovalType.Compliance,
                "Compliance approval required",
                "High-risk compliance profile requires manual approval.",
                state.Compliance,
                cancellationToken);

            return;
        }

        if (!state.Approvals.ArchitectureApproved)
        {
            await IssueApprovalAsync(
                state,
                ApprovalType.Architecture,
                "Architecture review required",
                "Mandatory approval before draft proposal generation.",
                BuildArchitecturePayload(state),
                cancellationToken);
        }
    }

    private async Task BuildDraftAndReviewAsync(RunState state, CancellationToken cancellationToken)
    {
        await EmitNodeLifecycleAsync(state, "DraftProposalAgent", "Drafting proposal markdown.", cancellationToken);

        state.Draft = new ProposalDraft(
            Markdown: BuildProposalMarkdown(state),
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            TemplateVersion: "v1-mvp");

        await EmitAsync(state, "ProposalDraft", "Draft proposal generated.", state.Draft, cancellationToken);

        await EmitNodeLifecycleAsync(state, "ProposalReviewAgent", "Reviewing draft for consistency and policy checks.", cancellationToken);

        state.ReviewFindings = new ReviewFindings(
            Issues: Array.Empty<ReviewIssue>(),
            RequiresRedraft: false,
            Summary: "Draft passed MVP review checks.");

        await EmitAsync(state, "ReviewFindings", "Proposal review complete.", state.ReviewFindings, cancellationToken);
    }

    private static string BuildProposalMarkdown(RunState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Proposal for {state.Request.Customer.Name}");
        sb.AppendLine();
        sb.AppendLine("## Qualification Summary");
        sb.AppendLine(state.Qualification.Summary);
        sb.AppendLine();
        sb.AppendLine("## Pricing Breakdown");

        foreach (PriceLine line in state.Pricing.Lines)
        {
            sb.AppendLine($"- {line.ProductName} ({line.Sku}) x {line.Quantity}: {line.LineTotal} {state.Request.Currency}");
        }

        sb.AppendLine($"- Subtotal: {state.Pricing.SubTotal} {state.Request.Currency}");
        sb.AppendLine($"- Discount: {state.Pricing.DiscountAmount} {state.Request.Currency}");
        sb.AppendLine($"- Total: {state.Pricing.Total} {state.Request.Currency}");
        sb.AppendLine();
        sb.AppendLine("## Compliance Notes");

        foreach (string clause in state.Compliance.RequiredClauses)
        {
            sb.AppendLine($"- {clause}");
        }

        sb.AppendLine();
        sb.AppendLine("## Requirements");

        foreach (string requirement in state.Requirements.MustHaves)
        {
            sb.AppendLine($"- {requirement}");
        }

        return sb.ToString();
    }

    private async Task<ProposalPackage> PublishAsync(RunState state, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_artifactRoot);
        string runDirectory = Path.Combine(_artifactRoot, state.RunId);
        Directory.CreateDirectory(runDirectory);

        string markdownPath = Path.Combine(runDirectory, "proposal.md");
        string content = state.Draft?.Markdown ?? "# Proposal\n\nDraft missing.";
        await File.WriteAllTextAsync(markdownPath, content, cancellationToken);

        await EmitNodeLifecycleAsync(state, "PublishExecutor", "Proposal markdown artifact written.", cancellationToken);

        string opportunityId = $"opp-{state.RunId[..8]}";
        state.AuditTrail.Add(new AuditEntry(DateTimeOffset.UtcNow, "system", "Published", markdownPath));

        return new ProposalPackage(
            state.RunId,
            markdownPath,
            state.Pricing,
            state.Compliance,
            opportunityId,
            state.AuditTrail.ToArray());
    }

    private static object BuildArchitecturePayload(RunState state)
    {
        return new
        {
            state.Request.LeadId,
            state.Request.Region,
            Requirements = state.Requirements.MustHaves,
            PricingTotal = state.Pricing.Total,
            ComplianceRisk = state.Compliance.RiskLevel.ToString(),
            Summary = "Approve architecture before drafting proposal."
        };
    }

    private static object BuildSendPayload(RunState state)
    {
        return new
        {
            state.RunId,
            DraftGeneratedAt = state.Draft?.GeneratedAtUtc,
            Total = state.Pricing.Total,
            Currency = state.Request.Currency
        };
    }

    private async Task IssueApprovalAsync(
        RunState state,
        ApprovalType approvalType,
        string title,
        string message,
        object payload,
        CancellationToken cancellationToken)
    {
        string approvalRequestId = Guid.NewGuid().ToString("N");
        var request = new ApprovalRequest(
            approvalRequestId,
            approvalType,
            title,
            message,
            payload,
            DateTimeOffset.UtcNow.Add(DefaultApprovalTimeout));

        state.PendingApprovals[approvalRequestId] = request;
        await EmitAsync(state, "ApprovalRequested", message, request, cancellationToken);
    }

    private async Task EmitNodeLifecycleAsync(RunState state, string nodeName, string outcome, CancellationToken cancellationToken)
    {
        await EmitAsync(state, "NodeStarted", $"{nodeName} started.", new { nodeName }, cancellationToken);
        await EmitAsync(state, "NodeCompleted", $"{nodeName} completed. {outcome}", new { nodeName }, cancellationToken);
    }

    private async Task EmitAsync(RunState state, string eventType, string message, object? data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var evt = new WorkflowEvent(state.RunId, eventType, message, data, DateTimeOffset.UtcNow);

        List<Channel<WorkflowEvent>> subscribers;
        lock (state.Sync)
        {
            state.History.Add(evt);
            subscribers = state.Subscribers.ToList();
        }

        foreach (Channel<WorkflowEvent> subscriber in subscribers)
        {
            await subscriber.Writer.WriteAsync(evt, cancellationToken);
        }
    }

    private async Task TerminateAsync(RunState state, string reason, CancellationToken cancellationToken)
    {
        await EmitAsync(state, "RunTerminated", reason, new { reason }, cancellationToken);
        CompleteSubscribers(state);
    }

    private static void CompleteSubscribers(RunState state)
    {
        List<Channel<WorkflowEvent>> subscribers;
        lock (state.Sync)
        {
            subscribers = state.Subscribers.ToList();
        }

        foreach (Channel<WorkflowEvent> subscriber in subscribers)
        {
            subscriber.Writer.TryComplete();
        }
    }

    private sealed class RunState
    {
        public RunState(
            string runId,
            QuoteRequest request,
            QualificationResult qualification,
            RequirementsSpec requirements,
            PricingResult pricing,
            ComplianceResult compliance)
        {
            RunId = runId;
            Request = request;
            Qualification = qualification;
            Requirements = requirements;
            Pricing = pricing;
            Compliance = compliance;
        }

        public string RunId { get; }
        public QuoteRequest Request { get; }
        public QualificationResult Qualification { get; }
        public RequirementsSpec Requirements { get; }
        public PricingResult Pricing { get; }
        public ComplianceResult Compliance { get; }
        public ProposalDraft? Draft { get; set; }
        public ReviewFindings? ReviewFindings { get; set; }

        public object Sync { get; } = new();
        public List<WorkflowEvent> History { get; } = new();
        public List<Channel<WorkflowEvent>> Subscribers { get; } = new();
        public ConcurrentDictionary<string, ApprovalRequest> PendingApprovals { get; } = new();
        public ApprovalStatus Approvals { get; } = new();
        public List<AuditEntry> AuditTrail { get; } = new();
    }

    private sealed class ApprovalStatus
    {
        public bool DiscountApproved { get; set; }
        public bool ComplianceApproved { get; set; }
        public bool ArchitectureApproved { get; set; }
        public bool SendApproved { get; set; }
    }
}