using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace InvoiceAutomation.Application.UseCases;

public sealed class ProcessBatchFileUseCase(
    IObjectStorage objectStorage,
    IInvoiceRepository invoiceRepository,
    IBatchJobRepository batchJobRepository,
    IMessageQueue messageQueue,
    PipelineSettings settings,
    ILogger<ProcessBatchFileUseCase> logger)
{
    private const NumberStyles StrictDecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
    private const int MaxRawItemDlqChars = 4096;

    public async Task<BatchJobDto> ExecuteAsync(
        string bucketName,
        string objectKey,
        string? jobId = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);

        string effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId.Trim();

        BatchJob? existingJob = !string.IsNullOrWhiteSpace(jobId)
            ? await batchJobRepository.GetByIdAsync(jobId, cancellationToken)
            : null;

        if (existingJob is not null && existingJob.IsTerminal)
        {
            logger.LogInformation(
                "Batch job {JobId} is already in terminal state {Status}; skipping duplicate delivery.",
                existingJob.JobId,
                existingJob.Status);
            return BatchJobDto.FromEntity(existingJob);
        }

        BatchJob job = existingJob ?? BatchJob.Start(bucketName, objectKey, jobId, retentionDays: settings.BatchJobRetentionDays);
        if (existingJob is not null)
        {
            job.ResetForAttempt();
        }

        if (!IsAllowedBatchSource(bucketName, objectKey, out string sourceError))
        {
            job.Fail(sourceError);
            await batchJobRepository.SaveAsync(job, cancellationToken);
            await SendFileFailureToDlqAsync(job, effectiveCorrelationId, sourceError, cancellationToken);
            logger.LogWarning("Rejected untrusted batch source for job {JobId}: {Reason}", job.JobId, sourceError);
            return BatchJobDto.FromEntity(job);
        }

        logger.LogInformation(
            "Processing batch job {JobId} for s3://{Bucket}/{Key} (CorrelationId={CorrelationId}).",
            job.JobId,
            bucketName,
            objectKey,
            effectiveCorrelationId);

        string rawJson;
        IReadOnlyDictionary<string, string> objectMetadata;
        try
        {
            long maxAllowedBytes = Math.Max(settings.MaxBatchFileSizeBytes, settings.MaxWorkerBatchFileSizeBytes);
            DownloadedBatchObject downloaded = await objectStorage.DownloadWithMetadataAsync(
                bucketName,
                objectKey,
                maxAllowedBytes,
                cancellationToken);
            rawJson = downloaded.Content;
            objectMetadata = downloaded.Metadata;
        }
        catch (Exception ex) when (ex is DomainValidationException or BatchObjectNotFoundException)
        {
            job.Fail(ex.Message);
            await batchJobRepository.SaveAsync(job, cancellationToken);
            await SendFileFailureToDlqAsync(job, effectiveCorrelationId, ex.Message, cancellationToken);
            logger.LogWarning(ex, "Batch job {JobId} failed permanently while downloading S3 object.", job.JobId);
            return BatchJobDto.FromEntity(job);
        }

        if (string.IsNullOrWhiteSpace(jobId) && TryReadMetadata(objectMetadata, "job-id", out string? metaJobId))
        {
            BatchJob? metaJob = await batchJobRepository.GetByIdAsync(metaJobId!, cancellationToken);
            if (metaJob is not null && metaJob.IsTerminal)
            {
                logger.LogInformation(
                    "Batch job {JobId} (resolved from S3 metadata) is already terminal ({Status}); skipping.",
                    metaJob.JobId,
                    metaJob.Status);
                return BatchJobDto.FromEntity(metaJob);
            }

            job = metaJob ?? BatchJob.Start(bucketName, objectKey, metaJobId, retentionDays: settings.BatchJobRetentionDays);
            if (metaJob is not null)
            {
                job.ResetForAttempt();
            }
        }

        if (string.IsNullOrWhiteSpace(correlationId) && TryReadMetadata(objectMetadata, "correlation-id", out string? metaCorrelationId))
        {
            effectiveCorrelationId = metaCorrelationId!;
        }

        string fileSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawJson)));

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            string reason = $"Malformed JSON file: {ex.Message}";
            job.SetFileMetadata(fileSha256, 0);
            job.Fail(reason);
            await batchJobRepository.SaveAsync(job, cancellationToken);
            await SendFileFailureToDlqAsync(job, effectiveCorrelationId, reason, cancellationToken);
            logger.LogError(ex, "Batch job {JobId} failed due to malformed JSON.", job.JobId);
            return BatchJobDto.FromEntity(job);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                const string reason = "Root JSON element must be an array of invoices.";
                job.SetFileMetadata(fileSha256, 0);
                job.Fail(reason);
                await batchJobRepository.SaveAsync(job, cancellationToken);
                await SendFileFailureToDlqAsync(job, effectiveCorrelationId, reason, cancellationToken);
                logger.LogWarning("Batch job {JobId} rejected: {Reason}", job.JobId, reason);
                return BatchJobDto.FromEntity(job);
            }

            int totalItems = document.RootElement.GetArrayLength();
            if (totalItems > settings.MaxBatchItems)
            {
                string reason = $"Batch contains {totalItems} items, exceeding maximum allowed limit of {settings.MaxBatchItems}.";
                job.SetFileMetadata(fileSha256, totalItems);
                job.Fail(reason);
                await batchJobRepository.SaveAsync(job, cancellationToken);
                await SendFileFailureToDlqAsync(job, effectiveCorrelationId, reason, cancellationToken);
                logger.LogWarning("Batch job {JobId} rejected: {Reason}", job.JobId, reason);
                return BatchJobDto.FromEntity(job);
            }

            job.SetFileMetadata(fileSha256, totalItems);

            var indexedItems = new List<(int Index, JsonElement Element)>(totalItems);
            int idx = 0;
            foreach (JsonElement element in document.RootElement.EnumerateArray())
            {
                indexedItems.Add((idx++, element));
            }

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(settings.MaxItemConcurrency, 1, 32),
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(
                indexedItems,
                parallelOptions,
                async (item, ct) =>
                {
                    await ProcessSingleItemAsync(job, objectKey, item.Index, item.Element, effectiveCorrelationId, ct);
                });
        }

        job.Complete();
        await batchJobRepository.SaveAsync(job, cancellationToken);

        logger.LogInformation(
            "Batch job {JobId} finished with status {Status}: total={Total}, succeeded={Succeeded}, duplicates={Duplicates}, failed={Failed}.",
            job.JobId,
            job.Status,
            job.TotalItems,
            job.SucceededCount,
            job.DuplicateCount,
            job.FailedCount);

        return BatchJobDto.FromEntity(job);
    }

    private bool IsAllowedBatchSource(string bucketName, string objectKey, out string error)
    {
        if (!string.Equals(bucketName.Trim(), settings.BucketName, StringComparison.Ordinal))
        {
            error = $"Bucket '{bucketName}' is not authorized for this ingestion pipeline.";
            return false;
        }

        if (objectKey.StartsWith('/')
            || objectKey.Contains("..", StringComparison.Ordinal)
            || objectKey.Any(char.IsControl))
        {
            error = $"Object key '{objectKey}' contains disallowed path segments or control characters.";
            return false;
        }

        if (!objectKey.StartsWith("incoming/", StringComparison.Ordinal))
        {
            error = $"Object key '{objectKey}' must reside under the 'incoming/' prefix.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private async Task ProcessSingleItemAsync(
        BatchJob job,
        string objectKey,
        int index,
        JsonElement element,
        string correlationId,
        CancellationToken cancellationToken)
    {
        string? rawInvoiceId = TryGetStringOrNull(element, "invoiceId");

        try
        {
            Invoice invoice = ParseInvoice(element, objectKey, job.JobId);
            bool inserted = await invoiceRepository.TryInsertAsync(invoice, cancellationToken);
            if (inserted)
            {
                job.RecordSucceeded();
            }
            else
            {
                job.RecordDuplicate();
                logger.LogInformation(
                    "Skipped duplicate invoice {InvoiceId} in batch job {JobId} at index {Index}.",
                    invoice.InvoiceId,
                    job.JobId,
                    index);
            }
        }
        catch (DomainValidationException ex)
        {
            string message = string.Join("; ", ex.Errors.SelectMany(kvp => kvp.Value.Select(v => $"{kvp.Key}: {v}")));
            var itemError = new BatchItemError(index, rawInvoiceId, "VALIDATION_ERROR", message);
            job.RecordItemFailure(itemError);
            await SendItemFailureToDlqAsync(job, index, rawInvoiceId, element.GetRawText(), message, correlationId, cancellationToken);
        }
        catch (FormatException ex)
        {
            var itemError = new BatchItemError(index, rawInvoiceId, "FORMAT_ERROR", ex.Message);
            job.RecordItemFailure(itemError);
            await SendItemFailureToDlqAsync(job, index, rawInvoiceId, element.GetRawText(), ex.Message, correlationId, cancellationToken);
        }
    }

    private static Invoice ParseInvoice(JsonElement element, string objectKey, string jobId)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Invoice item must be a JSON object.");
        }

        string? invoiceId = ReadStrictOptionalString(element, "invoiceId");
        string? customerId = ReadStrictOptionalString(element, "customerId");
        string? customerName = ReadStrictOptionalString(element, "customerName");
        string? currency = ReadStrictOptionalString(element, "currency");
        string? taxId = ReadStrictOptionalString(element, "taxId");

        if (!TryGetStrictDecimalProperty(element, "amount", out decimal amount))
        {
            throw new FormatException("Field 'amount' must be a valid decimal number using '.' as the decimal separator (no thousands separators).");
        }

        string? issuedAtRaw = ReadStrictOptionalString(element, "issuedAt");
        if (string.IsNullOrWhiteSpace(issuedAtRaw)
            || !DateOnly.TryParseExact(issuedAtRaw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly issuedAt))
        {
            throw new FormatException("Field 'issuedAt' must be a valid ISO date in yyyy-MM-dd format.");
        }

        return Invoice.Create(
            invoiceId,
            customerId,
            customerName,
            amount,
            currency,
            issuedAt,
            taxId,
            sourceFile: objectKey,
            batchJobId: jobId);
    }

    private static string? TryGetStringOrNull(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            }
        }

        return null;
    }

    private static string? ReadStrictOptionalString(JsonElement element, string propertyName)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => throw new FormatException($"Field '{propertyName}' must be a JSON string.")
                };
            }
        }

        return null;
    }

    private static bool TryGetStrictDecimalProperty(JsonElement element, string propertyName, out decimal value)
    {
        value = 0m;
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out value))
                {
                    return true;
                }

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? raw = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(raw)
                        && !raw.Contains(',', StringComparison.Ordinal)
                        && decimal.TryParse(raw, StrictDecimalStyles, CultureInfo.InvariantCulture, out value))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    private static bool TryReadMetadata(
        IReadOnlyDictionary<string, string> metadata,
        string key,
        out string? value)
    {
        foreach ((string k, string v) in metadata)
        {
            if ((string.Equals(k, key, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(k, $"x-amz-meta-{key}", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(v))
            {
                value = v.Trim();
                return true;
            }
        }

        value = null;
        return false;
    }

    private Task SendItemFailureToDlqAsync(
        BatchJob job,
        int index,
        string? invoiceId,
        string rawItemJson,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        string truncatedRaw = rawItemJson.Length > MaxRawItemDlqChars
            ? rawItemJson[..MaxRawItemDlqChars] + "...(truncated)"
            : rawItemJson;

        string envelope = JsonSerializer.Serialize(new
        {
            type = "BATCH_ITEM_FAILURE",
            jobId = job.JobId,
            bucketName = job.BucketName,
            objectKey = job.ObjectKey,
            itemIndex = index,
            invoiceId,
            reason,
            correlationId,
            rawItem = truncatedRaw,
            failedAtUtc = DateTimeOffset.UtcNow
        });

        return messageQueue.SendToDeadLetterAsync(envelope, reason, cancellationToken);
    }

    private Task SendFileFailureToDlqAsync(
        BatchJob job,
        string correlationId,
        string reason,
        CancellationToken cancellationToken)
    {
        string envelope = JsonSerializer.Serialize(new
        {
            type = "BATCH_FILE_FAILURE",
            jobId = job.JobId,
            bucketName = job.BucketName,
            objectKey = job.ObjectKey,
            reason,
            correlationId,
            failedAtUtc = DateTimeOffset.UtcNow
        });

        return messageQueue.SendToDeadLetterAsync(envelope, reason, cancellationToken);
    }
}
