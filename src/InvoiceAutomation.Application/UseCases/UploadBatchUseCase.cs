using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace InvoiceAutomation.Application.UseCases;

public sealed partial class UploadBatchUseCase(
    IObjectStorage objectStorage,
    IBatchJobRepository batchJobRepository,
    IMessageQueue messageQueue,
    PipelineSettings settings,
    ILogger<UploadBatchUseCase> logger)
{
    public async Task<BatchUploadResult> ExecuteAsync(
        string fileName,
        string jsonContent,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            throw new DomainValidationException("file", "Batch JSON content cannot be empty.");
        }

        int byteCount = Encoding.UTF8.GetByteCount(jsonContent);
        if (byteCount > settings.MaxBatchFileSizeBytes)
        {
            throw new DomainValidationException(
                "file",
                $"Batch file size ({byteCount} bytes) exceeds maximum allowed limit of {settings.MaxBatchFileSizeBytes} bytes.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new DomainValidationException("file", "Batch JSON root element must be an array of invoice objects.");
            }

            int itemCount = doc.RootElement.GetArrayLength();
            if (itemCount == 0)
            {
                throw new DomainValidationException("file", "Batch JSON array must contain at least one invoice item.");
            }

            if (itemCount > settings.MaxBatchItems)
            {
                throw new DomainValidationException(
                    "file",
                    $"Batch contains {itemCount} items, exceeding the maximum allowed limit of {settings.MaxBatchItems} items.");
            }
        }
        catch (JsonException ex)
        {
            throw new DomainValidationException("file", $"Invalid JSON payload: {ex.Message}");
        }

        string safeFileName = SanitizeFileName(fileName);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string jobId = $"JOB-{Guid.NewGuid():N}"[..20];
        string objectKey = $"incoming/{now.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}/{jobId}-{safeFileName}";
        string effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId.Trim();

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["job-id"] = jobId,
            ["correlation-id"] = effectiveCorrelationId
        };

        await objectStorage.UploadJsonAsync(settings.BucketName, objectKey, jsonContent, metadata, cancellationToken);

        BatchJob job = BatchJob.Start(settings.BucketName, objectKey, jobId, now, settings.BatchJobRetentionDays);
        await batchJobRepository.SaveAsync(job, cancellationToken);

        if (!settings.UseS3EventNotifications)
        {
            await messageQueue.EnqueueBatchJobAsync(
                new BatchIngestionMessage(job.JobId, settings.BucketName, objectKey, effectiveCorrelationId),
                cancellationToken);
        }

        logger.LogInformation(
            "Uploaded batch {JobId} to s3://{Bucket}/{Key} (UseS3EventNotifications={UseS3Events}, CorrelationId={CorrelationId}).",
            job.JobId,
            settings.BucketName,
            objectKey,
            settings.UseS3EventNotifications,
            effectiveCorrelationId);

        return new BatchUploadResult(job.JobId, settings.BucketName, objectKey, job.Status.ToString());
    }

    internal static string SanitizeFileName(string? fileName)
    {
        string raw = string.IsNullOrWhiteSpace(fileName) ? "batch.json" : fileName.Trim();
        int lastSlash = raw.LastIndexOfAny(['/', '\\']);
        string baseName = lastSlash >= 0 ? raw[(lastSlash + 1)..] : raw;

        string cleaned = UnsafeFileNameCharsRegex().Replace(baseName, "_");
        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = "batch.json";
        }

        if (!cleaned.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            cleaned += ".json";
        }

        return cleaned.Length > 100 ? cleaned[^100..] : cleaned;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeFileNameCharsRegex();
}
