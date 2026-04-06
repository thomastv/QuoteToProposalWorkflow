using System.Text.Json;
using QuoteToProposal.Core.Contracts;
using QuoteToProposal.Core.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
	options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
	options.SerializerOptions.WriteIndented = false;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

string artifactRoot = Path.Combine(builder.Environment.ContentRootPath, "artifacts");
builder.Services.AddSingleton<IQuoteRunService>(_ => new InMemoryQuoteRunService(artifactRoot));

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/", () => Results.Ok(new { service = "QuoteToProposal", framework = ".NET 10" }));

app.MapPost("/quote-runs", async (QuoteRequest request, IQuoteRunService runService, CancellationToken cancellationToken) =>
{
	if (request.LineItems.Count == 0)
	{
		return Results.BadRequest(new { error = "At least one line item is required." });
	}

	StartRunResult result = await runService.StartAsync(request, cancellationToken);
	return Results.Accepted($"/quote-runs/{result.RunId}", new { runId = result.RunId, duplicate = result.IsDuplicate });
});

app.MapGet("/quote-runs/{runId}/events", async (string runId, HttpContext httpContext, IQuoteRunService runService, CancellationToken cancellationToken) =>
{
	if (!runService.RunExists(runId))
	{
		httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
		await httpContext.Response.WriteAsJsonAsync(new { error = "Run not found." }, cancellationToken);
		return;
	}

	httpContext.Response.Headers.Append("Content-Type", "text/event-stream");
	httpContext.Response.Headers.Append("Cache-Control", "no-cache");

	await foreach (WorkflowEvent evt in runService.StreamEventsAsync(runId, cancellationToken))
	{
		if (cancellationToken.IsCancellationRequested)
		{
			break;
		}

		string json = JsonSerializer.Serialize(evt);
		await httpContext.Response.WriteAsync($"event: {evt.EventType}\n", cancellationToken);
		await httpContext.Response.WriteAsync($"data: {json}\n\n", cancellationToken);
		await httpContext.Response.Body.FlushAsync(cancellationToken);
	}
});

app.MapPost("/quote-runs/{runId}/responses", async (string runId, RunResponse response, IQuoteRunService runService, CancellationToken cancellationToken) =>
{
	SubmitResponseResult result = await runService.SubmitResponseAsync(runId, response, cancellationToken);
	return result.Accepted ? Results.Ok(new { accepted = true, message = result.Message }) : Results.BadRequest(new { accepted = false, message = result.Message });
});

app.Run();
