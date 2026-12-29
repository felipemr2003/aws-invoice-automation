using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;

namespace InvoiceAutomation.Application.Models;

public sealed record CreateInvoiceRequest(
    string? InvoiceId,
    string? CustomerId,
    string? CustomerName,
    decimal Amount,
    string? Currency,
    DateOnly IssuedAt,
    string? TaxId = null);

public sealed record CreateInvoiceResult(
    InvoiceDto Invoice,
    bool IsIdempotentReplay);

public sealed record InvoiceDto(
    string InvoiceId,
    string CustomerId,
    string CustomerName,
    decimal Amount,
    string Currency,
    DateOnly IssuedAt,
    string Status,
    string? TaxId,
    string? SourceFile,
    string? BatchJobId,
    DateTimeOffset CreatedAtUtc)
{
    public static InvoiceDto FromEntity(Invoice entity) => new(
        entity.InvoiceId,
        entity.CustomerId,
        entity.CustomerName,
        entity.Amount,
        entity.Currency,
        entity.IssuedAt,
        entity.Status.ToString(),
        entity.TaxId,
        entity.SourceFile,
        entity.BatchJobId,
        entity.CreatedAtUtc);
}

public sealed record BatchJobDto(
    string JobId,
    string BucketName,
    string ObjectKey,
    string FileSha256,
    string Status,
    int TotalItems,
    int SucceededCount,
    int DuplicateCount,
    int FailedCount,
    bool ErrorsTruncated,
    IReadOnlyList<BatchItemError> Errors,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? FailureReason)
{
    public static BatchJobDto FromEntity(BatchJob entity) => new(
        entity.JobId,
        entity.BucketName,
        entity.ObjectKey,
        entity.FileSha256,
        entity.Status.ToString(),
        entity.TotalItems,
        entity.SucceededCount,
        entity.DuplicateCount,
        entity.FailedCount,
        entity.ErrorsTruncated,
        entity.Errors,
        entity.CreatedAtUtc,
        entity.CompletedAtUtc,
        entity.FailureReason);
}

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    string? NextToken);

public sealed record BatchUploadResult(
    string JobId,
    string BucketName,
    string ObjectKey,
    string Status);

public sealed record PreSignedUploadResult(
    string JobId,
    string BucketName,
    string ObjectKey,
    string UploadUrl,
    string HttpMethod,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyDictionary<string, string> RequiredHeaders);

public sealed record BatchIngestionMessage(
    string JobId,
    string BucketName,
    string ObjectKey,
    string CorrelationId);

public sealed record QueueMessageEnvelope(
    string MessageId,
    string ReceiptHandle,
    string Body);

public sealed record IdempotencyRecord(
    string IdempotencyKey,
    string RequestHash,
    string InvoiceId,
    DateTimeOffset CreatedAtUtc,
    long ExpiresAtUnixSeconds);

public enum AtomicInsertOutcome
{
    Inserted = 0,
    DuplicateInvoice = 1,
    IdempotencyKeyExists = 2
}

public sealed record DlqRedriveResult(
    int RedrivenCount,
    int SkippedCount,
    IReadOnlyList<string> RedrivenMessageIds);

public sealed record DeadLetterSummaryDto(
    string MessageId,
    int ApproximateReceiveCount,
    DateTimeOffset? SentAtUtc,
    string BodyPreview)
{
    public static DeadLetterSummaryDto FromEntity(DeadLetterMessage message) => new(
        message.MessageId,
        message.ApproximateReceiveCount,
        message.SentAtUtc,
        message.Body.Length > 256 ? message.Body[..256] + "..." : message.Body);
}

public sealed record InvoiceQueryFilter(
    string? CustomerId = null,
    InvoiceStatus? Status = null,
    int Limit = 50,
    string? NextToken = null);
