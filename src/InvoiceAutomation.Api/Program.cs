using System.Text;
using System.Text.RegularExpressions;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Domain.Exceptions;
using InvoiceAutomation.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddAwsInfrastructure(builder.Configuration);

WebApplication app = builder.Build();

// 1. Centralized RFC 7807 ProblemDetails exception handling (registered first to wrap all middlewares)
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        IExceptionHandlerFeature? feature = context.Features.Get<IExceptionHandlerFeature>();
        Exception? ex = feature?.Error;
        ILogger logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GlobalExceptionHandler");

        IResult result = ex switch
        {
            DomainValidationException validationEx => Results.ValidationProblem(
                validationEx.Errors.ToDictionary(k => k.Key, v => v.Value),
                title: "Validation failed",
                detail: validationEx.Message,
                statusCode: StatusCodes.Status400BadRequest),

            BadHttpRequestException badReq => Results.Problem(
                title: "Invalid request",
                detail: "The request payload is malformed or contains invalid field types.",
                statusCode: badReq.StatusCode),

            DuplicateInvoiceException duplicateEx => Results.Problem(
                title: "Duplicate invoice",
                detail: duplicateEx.Message,
                statusCode: StatusCodes.Status409Conflict),

            IdempotencyConflictException conflictEx => Results.Problem(
                title: "Idempotency conflict",
                detail: conflictEx.Message,
                statusCode: StatusCodes.Status409Conflict),

            InvoiceNotFoundException notFoundEx => Results.Problem(
                title: "Invoice not found",
                detail: notFoundEx.Message,
                statusCode: StatusCodes.Status404NotFound),

            _ => LogAndBuildInternalError(logger, ex, context.Request.Path)
        };

        await result.ExecuteAsync(context);
    });
});

// 2. Sanitized Correlation ID middleware (protects against header injection / log forging)
app.Use(async (context, next) =>
{
    string correlationId = ResolveCorrelationId(context.Request.Headers);

    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    ILogger logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RequestScope");
    using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
    {
        await next();
    }
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "aws-invoice-automation",
    timestampUtc = DateTimeOffset.UtcNow
}))
.WithName("HealthCheck");

RouteGroupBuilder api = app.MapGroup("/api/v1");

api.MapPost("/invoices", async (
    CreateInvoiceRequest request,
    HttpContext httpContext,
    CreateInvoiceUseCase useCase,
    CancellationToken cancellationToken) =>
{
    string? idempotencyKey = httpContext.Request.Headers.TryGetValue("Idempotency-Key", out Microsoft.Extensions.Primitives.StringValues keyVal)
        ? keyVal.ToString()
        : null;

    CreateInvoiceResult result = await useCase.ExecuteAsync(request, idempotencyKey, cancellationToken);
    if (result.IsIdempotentReplay)
    {
        httpContext.Response.Headers["X-Idempotent-Replay"] = "true";
        return Results.Ok(result.Invoice);
    }

    return Results.Created($"/api/v1/invoices/{result.Invoice.InvoiceId}", result.Invoice);
})
.WithName("CreateInvoice");

api.MapGet("/invoices/{invoiceId}", async (
    string invoiceId,
    QueryInvoicesUseCase useCase,
    CancellationToken cancellationToken) =>
{
    InvoiceDto? invoice = await useCase.GetByIdAsync(invoiceId, cancellationToken);
    return invoice is null
        ? Results.Problem(
            title: "Invoice not found",
            detail: $"Invoice '{invoiceId}' was not found.",
            statusCode: StatusCodes.Status404NotFound)
        : Results.Ok(invoice);
})
.WithName("GetInvoiceById");

api.MapGet("/invoices", async (
    string? customerId,
    string? status,
    int? limit,
    QueryInvoicesUseCase useCase,
    CancellationToken cancellationToken) =>
{
    InvoiceStatus? parsedStatus = null;
    if (!string.IsNullOrWhiteSpace(status))
    {
        if (!Enum.TryParse<InvoiceStatus>(status, ignoreCase: true, out InvoiceStatus st))
        {
            throw new DomainValidationException("status", $"Invalid invoice status '{status}'.");
        }

        parsedStatus = st;
    }

    IReadOnlyList<InvoiceDto> invoices = await useCase.QueryAsync(
        new InvoiceQueryFilter(customerId, parsedStatus, limit ?? 50),
        cancellationToken);
    return Results.Ok(invoices);
})
.WithName("ListInvoices");

api.MapPost("/batches/upload", async (
    HttpContext httpContext,
    string? fileName,
    UploadBatchUseCase useCase,
    PipelineSettings settings,
    CancellationToken cancellationToken) =>
{
    if (httpContext.Request.ContentLength is long contentLength && contentLength > settings.MaxBatchFileSizeBytes)
    {
        return Results.Problem(
            title: "Payload too large",
            detail: $"Batch upload exceeds maximum allowed size of {settings.MaxBatchFileSizeBytes} bytes.",
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    (bool exceededLimit, string jsonBody) = await ReadBoundedUtf8Async(
        httpContext.Request.Body,
        settings.MaxBatchFileSizeBytes,
        cancellationToken);

    if (exceededLimit)
    {
        return Results.Problem(
            title: "Payload too large",
            detail: $"Batch upload exceeds maximum allowed size of {settings.MaxBatchFileSizeBytes} bytes.",
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    string? correlationId = httpContext.Items["CorrelationId"] as string;
    BatchUploadResult result = await useCase.ExecuteAsync(
        fileName ?? "batch.json",
        jsonBody,
        correlationId,
        cancellationToken);

    return Results.Accepted($"/api/v1/jobs/{result.JobId}", result);
})
.WithName("UploadInvoiceBatch");

api.MapGet("/jobs", async (
    int? limit,
    QueryBatchJobsUseCase useCase,
    CancellationToken cancellationToken) =>
{
    IReadOnlyList<BatchJobDto> jobs = await useCase.ListRecentAsync(limit ?? 50, cancellationToken);
    return Results.Ok(jobs);
})
.WithName("ListBatchJobs");

api.MapGet("/jobs/{jobId}", async (
    string jobId,
    QueryBatchJobsUseCase useCase,
    CancellationToken cancellationToken) =>
{
    BatchJobDto? job = await useCase.GetByIdAsync(jobId, cancellationToken);
    return job is null
        ? Results.Problem(
            title: "Batch job not found",
            detail: $"Batch job '{jobId}' was not found.",
            statusCode: StatusCodes.Status404NotFound)
        : Results.Ok(job);
})
.WithName("GetBatchJobById");

api.MapGet("/dlq", async (
    int? limit,
    DeadLetterQueueUseCase useCase,
    CancellationToken cancellationToken) =>
{
    IReadOnlyList<DeadLetterMessage> messages = await useCase.InspectAsync(limit ?? 10, cancellationToken);
    return Results.Ok(messages.Select(DeadLetterSummaryDto.FromEntity).ToArray());
})
.WithName("InspectDeadLetterQueue");

api.MapPost("/dlq/redrive", async (
    int? limit,
    DeadLetterQueueUseCase useCase,
    CancellationToken cancellationToken) =>
{
    return Results.Ok(await useCase.RedriveAsync(limit ?? 10, cancellationToken));
})
.WithName("RedriveDeadLetterQueue");

// Control-plane bootstrap is strictly restricted to local Development; production uses IaC/CLI.
if (app.Environment.IsDevelopment())
{
    api.MapPost("/admin/bootstrap", async (
        IAwsResourceBootstrapper bootstrapper,
        CancellationToken cancellationToken) =>
    {
        await bootstrapper.EnsureResourcesAsync(cancellationToken);
        return Results.Ok(new { status = "bootstrapped" });
    })
    .WithName("BootstrapAwsResources");
}

app.Run();

static IResult LogAndBuildInternalError(ILogger logger, Exception? ex, PathString path)
{
    logger.LogError(ex, "Unhandled exception while processing request {Path}.", path);
    return Results.Problem(
        title: "Internal server error",
        detail: "An unexpected error occurred. Check server logs using the X-Correlation-Id header.",
        statusCode: StatusCodes.Status500InternalServerError);
}

static string ResolveCorrelationId(IHeaderDictionary headers)
{
    if (headers.TryGetValue("X-Correlation-Id", out Microsoft.Extensions.Primitives.StringValues headerVal))
    {
        string candidate = headerVal.ToString().Trim();
        if (candidate.Length is >= 1 and <= 64 && SafeCorrelationIdRegex().IsMatch(candidate))
        {
            return candidate;
        }
    }

    return Guid.NewGuid().ToString("N");
}

static async Task<(bool ExceededLimit, string Content)> ReadBoundedUtf8Async(
    Stream stream,
    long maxBytes,
    CancellationToken cancellationToken)
{
    using var buffer = new MemoryStream();
    byte[] chunk = new byte[8192];
    long totalRead = 0;

    int read;
    while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
    {
        totalRead += read;
        if (totalRead > maxBytes)
        {
            return (true, string.Empty);
        }

        await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
    }

    return (false, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
}

public partial class Program
{
    [GeneratedRegex("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeCorrelationIdRegex();
}
