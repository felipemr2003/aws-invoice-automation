using InvoiceAutomation.Domain.Enums;

namespace InvoiceAutomation.Domain.Entities;

public sealed class BatchJob
{
    public const int MaxStoredErrors = 100;
    public const int MaxErrorMessageLength = 512;

    public string JobId { get; }
    public string BucketName { get; }
    public string ObjectKey { get; }
    public string FileSha256 { get; private set; }
    public BatchJobStatus Status { get; private set; }
    public int TotalItems { get; private set; }
    public int SucceededCount { get; private set; }
    public int DuplicateCount { get; private set; }
    public int FailedCount { get; private set; }
    public bool ErrorsTruncated { get; private set; }
    public IReadOnlyList<BatchItemError> Errors => _errors.AsReadOnly();
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public string? FailureReason { get; private set; }

    public bool IsTerminal => Status is BatchJobStatus.Completed or BatchJobStatus.CompletedWithErrors or BatchJobStatus.Failed;

    private readonly List<BatchItemError> _errors;

    private BatchJob(
        string jobId,
        string bucketName,
        string objectKey,
        string fileSha256,
        BatchJobStatus status,
        int totalItems,
        int succeededCount,
        int duplicateCount,
        int failedCount,
        bool errorsTruncated,
        IEnumerable<BatchItemError> errors,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? completedAtUtc,
        string? failureReason)
    {
        JobId = jobId;
        BucketName = bucketName;
        ObjectKey = objectKey;
        FileSha256 = fileSha256;
        Status = status;
        TotalItems = totalItems;
        SucceededCount = succeededCount;
        DuplicateCount = duplicateCount;
        FailedCount = failedCount;
        ErrorsTruncated = errorsTruncated;
        _errors = [.. errors];
        CreatedAtUtc = createdAtUtc;
        CompletedAtUtc = completedAtUtc;
        FailureReason = failureReason;
    }

    public static BatchJob Start(string bucketName, string objectKey, string? jobId = null, DateTimeOffset? createdAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);

        return new BatchJob(
            string.IsNullOrWhiteSpace(jobId) ? $"JOB-{Guid.NewGuid():N}"[..20] : jobId.Trim(),
            bucketName.Trim(),
            objectKey.Trim(),
            string.Empty,
            BatchJobStatus.Processing,
            0,
            0,
            0,
            0,
            false,
            [],
            createdAtUtc ?? DateTimeOffset.UtcNow,
            null,
            null);
    }

    public static BatchJob Rehydrate(
        string jobId,
        string bucketName,
        string objectKey,
        string fileSha256,
        BatchJobStatus status,
        int totalItems,
        int succeededCount,
        int duplicateCount,
        int failedCount,
        bool errorsTruncated,
        IEnumerable<BatchItemError> errors,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? completedAtUtc,
        string? failureReason)
    {
        return new BatchJob(
            jobId,
            bucketName,
            objectKey,
            fileSha256,
            status,
            totalItems,
            succeededCount,
            duplicateCount,
            failedCount,
            errorsTruncated,
            errors,
            createdAtUtc,
            completedAtUtc,
            failureReason);
    }

    public void ResetForAttempt()
    {
        Status = BatchJobStatus.Processing;
        TotalItems = 0;
        SucceededCount = 0;
        DuplicateCount = 0;
        FailedCount = 0;
        ErrorsTruncated = false;
        _errors.Clear();
        CompletedAtUtc = null;
        FailureReason = null;
    }

    public void SetFileMetadata(string fileSha256, int totalItems)
    {
        FileSha256 = fileSha256;
        TotalItems = totalItems;
    }

    public void RecordSucceeded() => SucceededCount++;

    public void RecordDuplicate() => DuplicateCount++;

    public void RecordItemFailure(BatchItemError error)
    {
        FailedCount++;
        if (_errors.Count < MaxStoredErrors)
        {
            string truncatedMessage = error.Message.Length > MaxErrorMessageLength
                ? error.Message[..MaxErrorMessageLength]
                : error.Message;
            string? truncatedInvoiceId = error.InvoiceId is not null && error.InvoiceId.Length > 64
                ? error.InvoiceId[..64]
                : error.InvoiceId;

            _errors.Add(error with { InvoiceId = truncatedInvoiceId, Message = truncatedMessage });
        }
        else
        {
            ErrorsTruncated = true;
        }
    }

    public void Complete(DateTimeOffset? completedAtUtc = null)
    {
        FailureReason = null;
        CompletedAtUtc = completedAtUtc ?? DateTimeOffset.UtcNow;
        Status = FailedCount > 0
            ? BatchJobStatus.CompletedWithErrors
            : BatchJobStatus.Completed;
    }

    public void Fail(string reason, DateTimeOffset? completedAtUtc = null)
    {
        FailureReason = reason.Length > MaxErrorMessageLength ? reason[..MaxErrorMessageLength] : reason;
        CompletedAtUtc = completedAtUtc ?? DateTimeOffset.UtcNow;
        Status = BatchJobStatus.Failed;
    }
}
