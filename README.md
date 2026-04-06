# QuoteToProposalWorkflow

Workflow-driven Quote to Proposal backend using C# on .NET 10.

This solution provides an MVP service that:
- Accepts initial leads/quote requests.
- Transforms them into structured qualification, requirements, pricing, and compliance outputs.
- Enforces mandatory human approval before architecture is finalized and before send/publish.
- Streams workflow events over Server-Sent Events (SSE).
- Publishes a proposal markdown artifact after final approval.

## Current MVP Status

Implemented in this repo:
- Minimal API host with three core endpoints.
- In-memory workflow orchestration service.
- Strongly typed domain contracts for request, outputs, approvals, and final package.
- Approval gates for discount, compliance, architecture, and send/publish.
- Idempotent run creation via `idempotencyKey`.
- Event history replay + live event stream for each run.

Not yet implemented:
- Durable checkpoint persistence.
- Real Microsoft Agent Framework workflow graph/executors.
- Real CRM/pricing/catalog/email integrations.
- Full automated test suite.

## Solution Structure

- `QuoteToProposalWorkflow.slnx`: solution file.
- `QuoteToProposal.Api`: ASP.NET Core Minimal API host.
- `QuoteToProposal.Core`: contracts and in-memory orchestration logic.
- `PLAN.md`: original planning document.

Key source files:
- `QuoteToProposal.Api/Program.cs`
- `QuoteToProposal.Core/Contracts/DomainContracts.cs`
- `QuoteToProposal.Core/Contracts/WorkflowEvents.cs`
- `QuoteToProposal.Core/Services/IQuoteRunService.cs`
- `QuoteToProposal.Core/Services/InMemoryQuoteRunService.cs`

## Architecture Diagram

```mermaid
graph TD
  Client[Client]
  Api[QuoteToProposal API]
  OpenApi[OpenAPI JSON]
  Service[InMemory Run Service]
  Intake[Intake and Qualification]
  ReqPrice[Requirements and Pricing]
  Compliance[Compliance]
  DiscountReq[Approval Request Discount]
  DiscountResp[Approval Response]
  ComplianceReq[Approval Request Compliance]
  ComplianceResp[Approval Response]
  ArchReq[Approval Request Architecture Mandatory]
  Draft[Draft Proposal]
  Review[Review Proposal]
  SendReq[Approval Request Send]
  SendResp[Approval Response]
  Publish[Publish]
  Artifact[Artifact proposal md]
  Events[Event stream and history]

  Client --> Api
  OpenApi --> Api
  Api --> Service
  Service --> Intake
  Intake --> ReqPrice
  ReqPrice --> Compliance
  Compliance --> DiscountReq
  DiscountReq --> DiscountResp
  DiscountResp --> ComplianceReq
  ComplianceReq --> ComplianceResp
  ComplianceResp --> ArchReq
  ArchReq --> Draft
  Draft --> Review
  Review --> SendReq
  SendReq --> SendResp
  SendResp --> Publish
  Publish --> Artifact
  Service --> Events
  Events --> Client
```

## Tech Stack

- .NET SDK: 10.x
- Runtime target: `net10.0`
- API style: ASP.NET Core Minimal APIs
- State: in-memory run store
- Artifacts: markdown files on local disk

## Workflow Lifecycle

A run follows this sequence in the current MVP implementation:

1. Intake accepted (`RunStarted`).
2. Qualification, requirements structuring, pricing, and compliance execute.
3. Conditional approvals:
   - Discount approval if requested discount exceeds policy threshold.
   - Compliance approval if request is high risk.
4. Mandatory architecture approval is always required before draft generation.
5. Draft and review execute after architecture approval.
6. Send/publish approval required.
7. On send approval, proposal markdown is written to disk and run completes.

Rejections/changes behavior:
- Discount/compliance/send rejected: run terminates.
- Architecture rejected or request-changes: workflow loops to rework and re-issues architecture approval.

## API Endpoints

### 1) Start a run

`POST /quote-runs`

Validates input and starts a run.

Response:
- `202 Accepted`
- Body:

```json
{
  "runId": "string",
  "duplicate": false
}
```

Validation currently enforced:
- `lineItems` must contain at least one item.

### 2) Stream events for a run

`GET /quote-runs/{runId}/events`

SSE stream with replay of existing events plus live updates.

SSE event format:
- `event: <EventType>`
- `data: <WorkflowEvent JSON>`

### 3) Submit human responses/approvals

`POST /quote-runs/{runId}/responses`

Body shape:

```json
{
  "approvalRequestId": "string",
  "approvalType": "Discount|Compliance|Architecture|Send",
  "decision": "Approved|Rejected|RequestChanges",
  "comments": "optional string",
  "approvedBy": "user@company.com"
}
```

Response:
- `200 OK` when accepted.
- `400 Bad Request` when request is invalid (wrong id/type, etc.).

## Domain Contracts Overview

Important contract records are defined in `QuoteToProposal.Core/Contracts/DomainContracts.cs`:
- Request input: `QuoteRequest`, `CustomerProfile`, `LineItem`
- Processing outputs: `QualificationResult`, `RequirementsSpec`, `PricingResult`, `ComplianceResult`, `ProposalDraft`, `ReviewFindings`
- Approval model: `ApprovalRequest`, `RunResponse`, `ApprovalType`, `ApprovalDecision`
- Final output: `ProposalPackage`

Event envelope:
- `WorkflowEvent` in `QuoteToProposal.Core/Contracts/WorkflowEvents.cs`

## Local Development

### Prerequisites

- .NET 10 SDK (`dotnet --version` should be 10.x)
- PowerShell 7+ (for example commands below)

### Restore and build

```powershell
dotnet restore .\QuoteToProposalWorkflow.slnx
dotnet build .\QuoteToProposalWorkflow.slnx
```

### Run API

```powershell
dotnet run --project .\QuoteToProposal.Api\QuoteToProposal.Api.csproj --urls http://localhost:5077
```

### Health check

```powershell
Invoke-RestMethod -Uri "http://localhost:5077/" -Method Get
```

Expected result:

```json
{
  "service": "QuoteToProposal",
  "framework": ".NET 10"
}
```

### Swagger and OpenAPI

Swagger is enabled in the API host for local development and exploration.

- OpenAPI JSON: `http://localhost:5077/swagger/v1/swagger.json`

Note: In some locked-down environments, application control policy can block Swagger UI assemblies. The OpenAPI JSON endpoint remains available and can still be used with external API tooling.

This is useful for quickly testing:
- `POST /quote-runs`
- `GET /quote-runs/{runId}/events`
- `POST /quote-runs/{runId}/responses`

## Example End-to-End Usage

### 1) Start a run

```powershell
$payload = @'
{
  "leadId":"lead-001",
  "customer":{
    "customerId":"cust-1",
    "name":"Contoso",
    "industry":"Healthcare",
    "companySize":"Enterprise",
    "contactEmail":"buyer@contoso.com"
  },
  "lineItems":[
    {"sku":"SKU-1","productName":"Platform License","quantity":10},
    {"sku":"SKU-2","productName":"Onboarding","quantity":2}
  ],
  "region":"regulated-us",
  "currency":"USD",
  "requestedTermMonths":12,
  "targetDiscount":0.20,
  "requirementsText":"must include implementation services; constraint: legal review required",
  "idempotencyKey":"key-001"
}
'@

$response = Invoke-RestMethod -Uri "http://localhost:5077/quote-runs" -Method Post -ContentType "application/json" -Body $payload
$response
```

### 2) Watch events

In another terminal:

```powershell
$runId = "<paste-run-id>"
Invoke-WebRequest -Uri "http://localhost:5077/quote-runs/$runId/events" -Method Get
```

Look for `ApprovalRequested` events in the stream. Each approval payload contains `approvalRequestId` and `approvalType`.

### 3) Submit an approval

```powershell
$runId = "<paste-run-id>"
$approvePayload = @'
{
  "approvalRequestId":"<paste-approval-request-id>",
  "approvalType":"Discount",
  "decision":"Approved",
  "comments":"Approved for strategic account",
  "approvedBy":"approver@contoso.com"
}
'@

Invoke-RestMethod -Uri "http://localhost:5077/quote-runs/$runId/responses" -Method Post -ContentType "application/json" -Body $approvePayload
```

Repeat for subsequent approval requests (`Compliance`, `Architecture`, `Send`) as emitted.

## Artifacts

When a run reaches send/publish approval and is approved:
- A markdown proposal is written under `QuoteToProposal.Api/artifacts/<RunId>/proposal.md`.

## Idempotency

If the same non-empty `idempotencyKey` is submitted multiple times, the service returns the original `runId` with `duplicate = true`.

## Error Handling Notes (Current MVP)

- Unknown run in event stream endpoint returns `404`.
- Missing line items in start request returns `400`.
- Invalid approval request id/type combination returns `400`.
- Some rejection decisions terminate the run with `RunTerminated` event.

## Design Notes

- The orchestrator is currently a deterministic in-memory state machine to unblock end-to-end development quickly.
- This is intentionally compatible with a future migration to Microsoft Agent Framework workflows and request/response ports.
- Approval before architecture is enforced as a hard gate to satisfy governance requirements.

## Roadmap

1. Replace in-memory orchestration with Microsoft Agent Framework workflow graph and typed executors.
2. Introduce checkpoint persistence and restore semantics.
3. Add stable run status endpoints and pending approvals endpoint.
4. Add integration adapters (`ICrmAdapter`, `IProductCatalog`, `IPricingEngine`, `IEmailSender`, `IDocRenderer`).
5. Add full test coverage (unit + integration + canned scenario scripts).

## Troubleshooting

- If `dotnet sln` commands fail, confirm solution filename is `QuoteToProposalWorkflow.slnx`.
- If SSE appears stuck, verify you are connected to the correct `runId` and that pending approvals are being submitted.
- If run creation always returns duplicate, change `idempotencyKey`.

## License

No license file is currently included. Add one before external distribution.
