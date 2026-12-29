using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace InvoiceAutomation.IntegrationTests;

public sealed class InvoicePipelineEndToEndTests(AwsEmulatorFixture emulator)
    : IClassFixture<AwsEmulatorFixture>, IDisposable
{
    private readonly string _runSuffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    private WebApplicationFactory<Program> CreateFactory(
        long maxBatchBytes = 5 * 1024 * 1024,
        bool enableApiSecurity = false,
        string? operatorKey = null,
        string? adminKey = null)
    {
        WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["ApiSecurity:Enabled"] = enableApiSecurity ? "true" : "false",
                        ["ApiSecurity:ApiKey"] = operatorKey,
                        ["ApiSecurity:AdminApiKey"] = adminKey,
                        ["AwsPipeline:ServiceUrl"] = emulator.ServiceUrl,
                        ["AwsPipeline:UseLocalEmulator"] = "true",
                        ["AwsPipeline:Region"] = "us-east-1",
                        ["AwsPipeline:RawInvoicesBucketName"] = $"raw-invoices-{_runSuffix}",
                        ["AwsPipeline:InvoicesTableName"] = $"invoices-{_runSuffix}",
                        ["AwsPipeline:BatchJobsTableName"] = $"jobs-{_runSuffix}",
                        ["AwsPipeline:IdempotencyTableName"] = $"idempotency-{_runSuffix}",
                        ["AwsPipeline:IngestionQueueName"] = $"ingestion-{_runSuffix}",
                        ["AwsPipeline:DeadLetterQueueName"] = $"dlq-{_runSuffix}",
                        ["AwsPipeline:MaxBatchFileSizeBytes"] = maxBatchBytes.ToString(CultureInfo.InvariantCulture)
                    });
                });
            });

        _factories.Add(factory);
        return factory;
    }

    [Fact]
    public async Task SyncApi_CreateIdempotentReplayConflictAndErrorContracts_WorkEndToEndAgainstDynamoDb()
    {
        WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage bootstrapResp = await client.PostAsync("/api/v1/admin/bootstrap", content: null);
        Assert.Equal(HttpStatusCode.OK, bootstrapResp.StatusCode);

        // 1. Malformed JSON must return 400 with RFC 7807 application/problem+json (never 500)
        using var malformedContent = new StringContent("""{"invoiceId":"INV-X","issuedAt":"22/12/2026"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage badJsonResp = await client.PostAsync("/api/v1/invoices", malformedContent);
        Assert.Equal(HttpStatusCode.BadRequest, badJsonResp.StatusCode);
        Assert.Equal("application/problem+json", badJsonResp.Content.Headers.ContentType?.MediaType);

        // 2. Non-existent invoice returns 404 ProblemDetails
        HttpResponseMessage notFoundResp = await client.GetAsync("/api/v1/invoices/DOES-NOT-EXIST");
        Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);
        Assert.Equal("application/problem+json", notFoundResp.Content.Headers.ContentType?.MediaType);

        // 3. Valid creation with Idempotency-Key + sanitized Correlation-Id
        var payload = new CreateInvoiceRequest(
            "INV-SYNC-001",
            "CUST-ALPHA",
            "Alpha Systems",
            750.25m,
            "BRL",
            new DateOnly(2026, 12, 22),
            "12.345.678/0001-90");

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(payload)
        };
        req1.Headers.Add("Idempotency-Key", "idem-sync-1");
        req1.Headers.Add("X-Correlation-Id", "corr-e2e-1");

        HttpResponseMessage resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        Assert.Equal("corr-e2e-1", resp1.Headers.GetValues("X-Correlation-Id").Single());

        // 4. Same Idempotency-Key + same payload -> 200 OK replay (atomic TransactWriteItems)
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(payload)
        };
        req2.Headers.Add("Idempotency-Key", "idem-sync-1");

        HttpResponseMessage resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Equal("true", resp2.Headers.GetValues("X-Idempotent-Replay").Single());

        // 5. Same Idempotency-Key + different payload -> 409 Conflict ProblemDetails
        var mutatedPayload = payload with { Amount = 999.99m };
        using var req3 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(mutatedPayload)
        };
        req3.Headers.Add("Idempotency-Key", "idem-sync-1");

        HttpResponseMessage resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.Conflict, resp3.StatusCode);
        Assert.Equal("application/problem+json", resp3.Content.Headers.ContentType?.MediaType);

        // 6. Query by GSI (customerId + status combined) and O(1) GetById
        InvoiceDto? fetched = await client.GetFromJsonAsync<InvoiceDto>("/api/v1/invoices/INV-SYNC-001");
        Assert.NotNull(fetched);
        Assert.Equal(750.25m, fetched.Amount);

        PagedResult<InvoiceDto>? byCustomerAndStatus = await client.GetFromJsonAsync<PagedResult<InvoiceDto>>("/api/v1/invoices?customerId=CUST-ALPHA&status=Processed");
        Assert.NotNull(byCustomerAndStatus);
        Assert.Single(byCustomerAndStatus.Items);
        Assert.Equal("INV-SYNC-001", byCustomerAndStatus.Items[0].InvoiceId);
    }

    [Fact]
    public async Task AsyncBatchPipeline_UploadS3_EnqueueSqs_ProcessWorker_TracksPartialErrorsAndGuardsDlqRedrive()
    {
        WebApplicationFactory<Program> factory = CreateFactory(maxBatchBytes: 4096);
        using HttpClient client = factory.CreateClient();

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAwsResourceBootstrapper>().EnsureResourcesAsync();
        }

        // Oversized upload must return 413 Payload Too Large before buffering
        using var oversized = new StringContent("[" + new string(' ', 5000) + "]", Encoding.UTF8, "application/json");
        HttpResponseMessage tooLargeResp = await client.PostAsync("/api/v1/batches/upload?fileName=big.json", oversized);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLargeResp.StatusCode);

        const string batchJson = """
            [
              {"invoiceId":"INV-B-001","customerId":"CUST-BETA","customerName":"Beta Ltd","amount":500.00,"currency":"USD","issuedAt":"2026-12-20"},
              {"invoiceId":"INV-B-001","customerId":"CUST-BETA","customerName":"Beta Ltd","amount":500.00,"currency":"USD","issuedAt":"2026-12-20"},
              {"invoiceId":"INV-B-002","customerId":"CUST-BETA","customerName":"Beta Ltd","amount":125.50,"currency":"BRL","issuedAt":"2026-12-21"},
              {"invoiceId":"INV-B-BAD","customerId":"CUST-BETA","customerName":"Beta Ltd","amount":"150,75","currency":"BRL","issuedAt":"2026-12-21"}
            ]
            """;

        using var uploadContent = new StringContent(batchJson, Encoding.UTF8, "application/json");
        HttpResponseMessage uploadResponse = await client.PostAsync("/api/v1/batches/upload?fileName=december+invoices.json", uploadContent);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);

        BatchUploadResult? uploadResult = await uploadResponse.Content.ReadFromJsonAsync<BatchUploadResult>();
        Assert.NotNull(uploadResult);

        using var function = new InvoiceBatchFunction(factory.Services);
        var runner = new LocalQueueWorkerRunner(
            factory.Services.GetRequiredService<IMessageQueue>(),
            function,
            factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LocalQueueWorkerRunner>>());

        WorkerPollSummary summary = await runner.DrainOnceAsync();
        Assert.Equal(1, summary.Received);
        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(0, summary.Failed);

        BatchJobDto? job = await client.GetFromJsonAsync<BatchJobDto>($"/api/v1/jobs/{uploadResult.JobId}");
        Assert.NotNull(job);
        Assert.Equal("CompletedWithErrors", job.Status);
        Assert.Equal(4, job.TotalItems);
        Assert.Equal(2, job.SucceededCount);
        Assert.Equal(1, job.DuplicateCount);
        Assert.Equal(1, job.FailedCount);
        Assert.Single(job.Errors);
        Assert.Equal("INV-B-BAD", job.Errors[0].InvoiceId);

        PagedResult<InvoiceDto>? betaInvoices = await client.GetFromJsonAsync<PagedResult<InvoiceDto>>("/api/v1/invoices?customerId=CUST-BETA&status=Processed");
        Assert.NotNull(betaInvoices);
        Assert.Equal(2, betaInvoices.Items.Count);

        // Verify DLQ inspection returns sanitized DTOs (no ReceiptHandle) and redrive skips BATCH_ITEM_FAILURE
        List<DeadLetterSummaryDto>? dlqMessages = await client.GetFromJsonAsync<List<DeadLetterSummaryDto>>("/api/v1/dlq");
        Assert.NotNull(dlqMessages);
        Assert.Single(dlqMessages);
        Assert.Contains("INV-B-BAD", dlqMessages[0].BodyPreview, StringComparison.Ordinal);

        // Push a genuinely redrivable transport failure message directly to DLQ and verify redrive handles it safely
        IMessageQueue queue = factory.Services.GetRequiredService<IMessageQueue>();
        await queue.SendToDeadLetterAsync(
            $$"""{"jobId":"JOB-REDRIVE-1","bucketName":"raw-invoices-{{_runSuffix}}","objectKey":"{{uploadResult.ObjectKey}}","correlationId":"corr-r1"}""",
            "Simulated transient failure");

        HttpResponseMessage redriveResp = await client.PostAsync("/api/v1/dlq/redrive?limit=10", content: null);
        Assert.Equal(HttpStatusCode.OK, redriveResp.StatusCode);
        DlqRedriveResult? redriveResult = await redriveResp.Content.ReadFromJsonAsync<DlqRedriveResult>();
        Assert.NotNull(redriveResult);
        Assert.Equal(1, redriveResult.RedrivenCount);
    }

    [Fact]
    public async Task ApiSecurity_EnforcesOperatorAndAdminApiKeysWithProblemDetails()
    {
        WebApplicationFactory<Program> factory = CreateFactory(
            enableApiSecurity: true,
            operatorKey: "op-secret-key-123",
            adminKey: "adm-secret-key-456");

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAwsResourceBootstrapper>().EnsureResourcesAsync();
        }

        using HttpClient client = factory.CreateClient();

        // Health endpoint remains anonymous
        HttpResponseMessage healthResp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

        // Missing key -> 401 ProblemDetails
        HttpResponseMessage unauthResp = await client.GetAsync("/api/v1/invoices");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        Assert.Equal("application/problem+json", unauthResp.Content.Headers.ContentType?.MediaType);

        // Operator key can list invoices, but gets 403 on AdminOnly DLQ endpoint
        using var opInvoicesReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/invoices");
        opInvoicesReq.Headers.Add("X-Api-Key", "op-secret-key-123");
        HttpResponseMessage opInvoicesResp = await client.SendAsync(opInvoicesReq);
        Assert.Equal(HttpStatusCode.OK, opInvoicesResp.StatusCode);

        using var opDlqReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dlq");
        opDlqReq.Headers.Add("X-Api-Key", "op-secret-key-123");
        HttpResponseMessage opDlqResp = await client.SendAsync(opDlqReq);
        Assert.Equal(HttpStatusCode.Forbidden, opDlqResp.StatusCode);
        Assert.Equal("application/problem+json", opDlqResp.Content.Headers.ContentType?.MediaType);

        // Admin key can access DLQ endpoint
        using var adminDlqReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dlq");
        adminDlqReq.Headers.Add("X-Api-Key", "adm-secret-key-456");
        HttpResponseMessage adminDlqResp = await client.SendAsync(adminDlqReq);
        Assert.Equal(HttpStatusCode.OK, adminDlqResp.StatusCode);
    }

    [Fact]
    public async Task ChronologicalGsiPagination_AndPreSignedS3Upload_WorkEndToEnd()
    {
        WebApplicationFactory<Program> factory = CreateFactory();
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAwsResourceBootstrapper>().EnsureResourcesAsync();
        }

        using HttpClient client = factory.CreateClient();

        // Seed 3 invoices with deterministic spacing for chronological GSI paging
        for (int i = 1; i <= 3; i++)
        {
            var req = new CreateInvoiceRequest($"INV-PAGE-{i}", "CUST-P", "Pager Corp", 100m * i, "BRL", new DateOnly(2026, 12, 20));
            HttpResponseMessage createResp = await client.PostAsJsonAsync("/api/v1/invoices", req);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            await Task.Delay(15);
        }

        // Page 1 (limit=2) -> returns 2 newest items + NextToken
        PagedResult<InvoiceDto>? page1 = await client.GetFromJsonAsync<PagedResult<InvoiceDto>>("/api/v1/invoices?limit=2");
        Assert.NotNull(page1);
        Assert.Equal(2, page1.Items.Count);
        Assert.False(string.IsNullOrWhiteSpace(page1.NextToken));

        // Page 2 using NextToken -> returns remaining 1 item
        PagedResult<InvoiceDto>? page2 = await client.GetFromJsonAsync<PagedResult<InvoiceDto>>(
            $"/api/v1/invoices?limit=2&nextToken={Uri.EscapeDataString(page1.NextToken)}");
        Assert.NotNull(page2);
        Assert.Single(page2.Items);
        Assert.Null(page2.NextToken);

        HashSet<string> allIds = [.. page1.Items.Concat(page2.Items).Select(x => x.InvoiceId)];
        Assert.Equal(3, allIds.Count);

        // Invalid pagination cursor returns 400 ProblemDetails
        HttpResponseMessage badCursorResp = await client.GetAsync("/api/v1/invoices?nextToken=invalid-cursor!!!");
        Assert.Equal(HttpStatusCode.BadRequest, badCursorResp.StatusCode);
        Assert.Equal("application/problem+json", badCursorResp.Content.Headers.ContentType?.MediaType);

        // Passing an invoices cursor into /api/v1/jobs must fail with 400 ProblemDetails (never 500)
        HttpResponseMessage crossScopeResp = await client.GetAsync($"/api/v1/jobs?nextToken={Uri.EscapeDataString(page1.NextToken)}");
        Assert.Equal(HttpStatusCode.BadRequest, crossScopeResp.StatusCode);
        Assert.Equal("application/problem+json", crossScopeResp.Content.Headers.ContentType?.MediaType);

        // Request pre-signed S3 upload URL and PUT directly to emulated S3
        HttpResponseMessage preSignResp = await client.PostAsync("/api/v1/batches/upload-url?fileName=presigned-batch.json", content: null);
        Assert.Equal(HttpStatusCode.OK, preSignResp.StatusCode);
        PreSignedUploadResult? preSigned = await preSignResp.Content.ReadFromJsonAsync<PreSignedUploadResult>();
        Assert.NotNull(preSigned);
        Assert.Equal("PUT", preSigned.HttpMethod);

        using var rawHttp = new HttpClient();
        using var putReq = new HttpRequestMessage(HttpMethod.Put, preSigned.UploadUrl)
        {
            Content = new StringContent("""[{"invoiceId":"INV-PS-1","customerId":"C1","customerName":"PreSign","amount":42.00,"currency":"BRL","issuedAt":"2026-12-20"}]""", Encoding.UTF8, "application/json")
        };
        foreach ((string headerName, string headerValue) in preSigned.RequiredHeaders)
        {
            if (!string.Equals(headerName, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                putReq.Headers.TryAddWithoutValidation(headerName, headerValue);
            }
        }

        HttpResponseMessage s3PutResp = await rawHttp.SendAsync(putReq);
        Assert.True(s3PutResp.IsSuccessStatusCode, $"Pre-signed PUT failed with {s3PutResp.StatusCode}");

        // Verify pending job is listed chronologically via BatchJobs recent-created-index GSI
        PagedResult<BatchJobDto>? jobsPage = await client.GetFromJsonAsync<PagedResult<BatchJobDto>>("/api/v1/jobs?limit=10");
        Assert.NotNull(jobsPage);
        Assert.Contains(jobsPage.Items, j => j.JobId == preSigned.JobId && j.Status == "Pending");
    }

    public void Dispose()
    {
        foreach (WebApplicationFactory<Program> factory in _factories)
        {
            factory.Dispose();
        }
    }
}
