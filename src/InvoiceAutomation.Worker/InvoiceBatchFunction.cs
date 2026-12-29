using System.Net;
using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Infrastructure;
using InvoiceAutomation.Infrastructure.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace InvoiceAutomation.Worker;

public sealed class InvoiceBatchFunction : IDisposable
{
    private static readonly TimeSpan DeadlineSafetyMargin = TimeSpan.FromSeconds(5);

    private readonly IServiceProvider _serviceProvider;
    private readonly bool _ownsServiceProvider;
    private readonly ILogger<InvoiceBatchFunction> _logger;

    public InvoiceBatchFunction()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddJsonConsole(options => options.IncludeScopes = true);
            builder.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
        });
        services.AddAwsInfrastructure(configuration);

        _serviceProvider = services.BuildServiceProvider();
        _ownsServiceProvider = true;
        _logger = _serviceProvider.GetRequiredService<ILogger<InvoiceBatchFunction>>();

        // Trigger eager options validation on Lambda cold start (since IHostedService does not run here)
        _ = _serviceProvider.GetRequiredService<IOptions<AwsPipelineOptions>>().Value;
    }

    public InvoiceBatchFunction(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _ownsServiceProvider = false;
        _logger = _serviceProvider.GetRequiredService<ILogger<InvoiceBatchFunction>>();
    }

    /// <summary>
    /// Strict 2-parameter AWS Lambda entrypoint compatible with the .NET managed Lambda runtime.
    /// Derives a deadline CancellationToken from <see cref="ILambdaContext.RemainingTime"/> so partial
    /// batch failures are reported cleanly before hard timeout.
    /// </summary>
    public async Task<SQSBatchResponse> FunctionHandlerAsync(SQSEvent sqsEvent, ILambdaContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        using var cts = CreateDeadlineTokenSource(context.RemainingTime);
        return await ProcessBatchAsync(sqsEvent, context, cts?.Token ?? CancellationToken.None);
    }

    public async Task<SQSBatchResponse> ProcessBatchAsync(
        SQSEvent sqsEvent,
        ILambdaContext? context = null,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();
        if (sqsEvent?.Records is null || sqsEvent.Records.Count == 0)
        {
            return new SQSBatchResponse(failures);
        }

        for (int i = 0; i < sqsEvent.Records.Count; i++)
        {
            SQSEvent.SQSMessage record = sqsEvent.Records[i];

            if (cancellationToken.IsCancellationRequested)
            {
                AddRemainingAsFailures(sqsEvent.Records, i, failures);
                break;
            }

            try
            {
                await ProcessRecordAsync(record, context?.AwsRequestId, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Lambda execution deadline approaching while processing SQS message {MessageId}. Reporting remaining messages as batch item failures.",
                    record.MessageId);
                AddRemainingAsFailures(sqsEvent.Records, i, failures);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Transient failure while processing SQS message {MessageId}. Reporting batch item failure for retry.",
                    record.MessageId);
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }

        return new SQSBatchResponse(failures);
    }

    private static void AddRemainingAsFailures(
        List<SQSEvent.SQSMessage> records,
        int startIndex,
        List<SQSBatchResponse.BatchItemFailure> failures)
    {
        for (int j = startIndex; j < records.Count; j++)
        {
            failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = records[j].MessageId });
        }
    }

    private static CancellationTokenSource? CreateDeadlineTokenSource(TimeSpan remainingTime)
    {
        if (remainingTime <= TimeSpan.Zero)
        {
            return null;
        }

        TimeSpan effectiveTimeout = remainingTime > DeadlineSafetyMargin + TimeSpan.FromSeconds(1)
            ? remainingTime - DeadlineSafetyMargin
            : remainingTime;

        return new CancellationTokenSource(effectiveTimeout);
    }

    private async Task ProcessRecordAsync(
        SQSEvent.SQSMessage record,
        string? awsRequestId,
        CancellationToken cancellationToken)
    {
        using IServiceScope scope = _serviceProvider.CreateScope();
        ProcessBatchFileUseCase processor = scope.ServiceProvider.GetRequiredService<ProcessBatchFileUseCase>();
        IMessageQueue queue = scope.ServiceProvider.GetRequiredService<IMessageQueue>();

        List<BatchIngestionMessage> targets = ParseTargets(record.Body, awsRequestId, out bool isS3TestEvent);
        if (isS3TestEvent)
        {
            _logger.LogInformation("Acknowledged S3 bucket notification test event (MessageId={MessageId}).", record.MessageId);
            return;
        }

        if (targets.Count == 0)
        {
            string reason = $"Unrecognized SQS payload for message '{record.MessageId}'.";
            _logger.LogWarning("{Reason}", reason);
            await queue.SendToDeadLetterAsync(record.Body ?? string.Empty, reason, cancellationToken);
            return;
        }

        foreach (BatchIngestionMessage target in targets)
        {
            using (_logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = target.CorrelationId }))
            {
                await processor.ExecuteAsync(
                    target.BucketName,
                    target.ObjectKey,
                    string.IsNullOrWhiteSpace(target.JobId) ? null : target.JobId,
                    target.CorrelationId,
                    cancellationToken);
            }
        }
    }

    public static List<BatchIngestionMessage> ParseTargets(
        string? body,
        string? fallbackCorrelationId,
        out bool isS3TestEvent)
    {
        isS3TestEvent = false;
        var results = new List<BatchIngestionMessage>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return results;
        }

        string correlationId = string.IsNullOrWhiteSpace(fallbackCorrelationId)
            ? Guid.NewGuid().ToString("N")
            : fallbackCorrelationId;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return results;
            }

            if (string.Equals(TryGetString(root, "Event"), "s3:TestEvent", StringComparison.OrdinalIgnoreCase))
            {
                isS3TestEvent = true;
                return results;
            }

            // Route A: Native S3 Event Notification forwarded to SQS (URL-decode keys only here)
            if (root.TryGetProperty("Records", out JsonElement recordsEl) && recordsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement rec in recordsEl.EnumerateArray())
                {
                    if (rec.TryGetProperty("s3", out JsonElement s3El)
                        && s3El.TryGetProperty("bucket", out JsonElement bucketEl)
                        && bucketEl.TryGetProperty("name", out JsonElement bucketNameEl)
                        && s3El.TryGetProperty("object", out JsonElement objEl)
                        && objEl.TryGetProperty("key", out JsonElement keyEl))
                    {
                        string? bucket = bucketNameEl.GetString();
                        string? rawKey = keyEl.GetString();
                        if (!string.IsNullOrWhiteSpace(bucket) && !string.IsNullOrWhiteSpace(rawKey))
                        {
                            string decodedKey = WebUtility.UrlDecode(rawKey);
                            string extractedJobId = ExtractJobIdFromObjectKey(decodedKey);
                            results.Add(new BatchIngestionMessage(extractedJobId, bucket, decodedKey, correlationId));
                        }
                    }
                }

                return results;
            }

            // Route B: Direct BatchIngestionMessage from API/CLI (keys are already literal, do NOT URL-decode)
            string? directBucket = TryGetString(root, "bucketName");
            string? directKey = TryGetString(root, "objectKey");
            if (!string.IsNullOrWhiteSpace(directBucket) && !string.IsNullOrWhiteSpace(directKey))
            {
                string jobId = TryGetString(root, "jobId") ?? string.Empty;
                string msgCorrelation = TryGetString(root, "correlationId") ?? correlationId;
                results.Add(new BatchIngestionMessage(jobId, directBucket, directKey, msgCorrelation));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return results;
    }

    private static string ExtractJobIdFromObjectKey(string objectKey)
    {
        int slashIdx = objectKey.LastIndexOf('/');
        string fileName = slashIdx >= 0 ? objectKey[(slashIdx + 1)..] : objectKey;
        if (fileName.StartsWith("JOB-", StringComparison.Ordinal) && fileName.Length >= 21 && fileName[20] == '-')
        {
            return fileName[..20];
        }

        return string.Empty;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsServiceProvider && _serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
