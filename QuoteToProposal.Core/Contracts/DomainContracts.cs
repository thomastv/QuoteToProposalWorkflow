using System.Text.Json.Serialization;

namespace QuoteToProposal.Core.Contracts;

public sealed record QuoteRequest(
    string LeadId,
    CustomerProfile Customer,
    IReadOnlyList<LineItem> LineItems,
    string Region,
    string Currency,
    int RequestedTermMonths,
    decimal TargetDiscount,
    string RequirementsText,
    string? IdempotencyKey = null);

public sealed record CustomerProfile(
    string CustomerId,
    string Name,
    string Industry,
    string CompanySize,
    string ContactEmail);

public sealed record LineItem(string Sku, string ProductName, int Quantity);

public sealed record QualificationResult(
    bool IsIcpFit,
    bool MissingCriticalInfo,
    IReadOnlyList<string> Risks,
    IReadOnlyList<string> RecommendedQuestions,
    string Summary);

public sealed record RequirementsSpec(
    IReadOnlyList<string> MustHaves,
    IReadOnlyList<string> NiceToHaves,
    IReadOnlyList<string> Constraints);

public sealed record PriceLine(string Sku, string ProductName, int Quantity, decimal UnitPrice, decimal LineTotal);

public sealed record DiscountPolicyDecision(bool NeedsApproval, decimal MaxAutoDiscount, string Reason);

public sealed record PricingResult(
    IReadOnlyList<PriceLine> Lines,
    decimal SubTotal,
    decimal RequestedDiscount,
    decimal DiscountAmount,
    decimal Total,
    DiscountPolicyDecision PolicyDecision,
    IReadOnlyList<string> Assumptions);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ComplianceRiskLevel
{
    Low,
    Medium,
    High
}

public sealed record ComplianceResult(
    ComplianceRiskLevel RiskLevel,
    IReadOnlyList<string> RequiredClauses,
    IReadOnlyList<string> RedFlags,
    bool RequiresApproval);

public sealed record ProposalDraft(string Markdown, DateTimeOffset GeneratedAtUtc, string TemplateVersion);

public sealed record ReviewIssue(string Severity, string Message, string SuggestedFix);

public sealed record ReviewFindings(
    IReadOnlyList<ReviewIssue> Issues,
    bool RequiresRedraft,
    string Summary);

public sealed record ApprovalRequest(
    string ApprovalRequestId,
    ApprovalType ApprovalType,
    string Title,
    string Message,
    object Payload,
    DateTimeOffset ExpiresAtUtc);

public sealed record RunResponse(
    string ApprovalRequestId,
    ApprovalType ApprovalType,
    ApprovalDecision Decision,
    string? Comments,
    string ApprovedBy);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApprovalType
{
    Discount,
    Compliance,
    Architecture,
    Send
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApprovalDecision
{
    Approved,
    Rejected,
    RequestChanges
}

public sealed record AuditEntry(DateTimeOffset AtUtc, string Actor, string Action, string Details);

public sealed record ProposalPackage(
    string RunId,
    string ProposalMarkdownPath,
    PricingResult Pricing,
    ComplianceResult Compliance,
    string OpportunityId,
    IReadOnlyList<AuditEntry> AuditTrail);

public sealed record StartRunResult(string RunId, bool IsDuplicate);

public sealed record SubmitResponseResult(bool Accepted, string Message);
