using System.Globalization;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace InvoiceAutomation.Application.UseCases;

public sealed class RequestBatchUploadUrlUseCase(
    IObjectStorage objectStorage,
    IBatchJobRepository batchJobRepository,
    PipelineSettings settings,
    ILogger<RequestBatchUploadUrlUseCase> logger)
{
    public async Task<PreSignedUploadResult> ExecuteAsync(
        string? fileName,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        string safeFileName = UploadBatchUseCase.SanitizeFileName(fileName);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string jobId = $"JOB-{Guid.NewGuid():N}"[..20];
        string objectKey = $"incoming/{now.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}/{jobId}-{safeFileName}";
        string effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId.Trim();

        TimeSpan expiresIn = TimeSpan.FromMinutes(Math.Clamp(settings.PreSignedUrlExpirationMinutes, 1, 60));
        DateTimeOffset expiresAtUtc = now.Add(expiresIn);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["job-id"] = jobId,
            ["correlation-id"] = effectiveCorrelationId
        };

        string uploadUrl = objectStorage.GeneratePreSignedUploadUrl(
            settings.BucketName,
            objectKey,
            "application/json",
            expiresIn,
            metadata);

        BatchJob job = BatchJob.CreatePending(settings.BucketName, objectKey, jobId, now, settings.BatchJobRetentionDays);
        await batchJobRepository.SaveAsync(job, cancellationToken);

        logger.LogInformation(
            "Generated pre-signed S3 upload URL for job {JobId} at s3://{Bucket}/{Key} (expires {ExpiresAtUtc:O}).",
            job.JobId,
            settings.BucketName,
            objectKey,
            expiresAtUtc);

        var requiredHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Content-Type"] = "application/json",
            ["x-amz-meta-job-id"] = jobId,
            ["x-amz-meta-correlation-id"] = effectiveCorrelationId
        };

        return new PreSignedUploadResult(
            job.JobId,
            settings.BucketName,
            objectKey,
            uploadUrl,
            "PUT",
            expiresAtUtc,
            requiredHeaders);
    }
}
