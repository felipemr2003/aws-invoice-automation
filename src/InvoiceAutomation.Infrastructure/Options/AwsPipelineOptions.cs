using System.ComponentModel.DataAnnotations;

namespace InvoiceAutomation.Infrastructure.Options;

public sealed class AwsPipelineOptions
{
    public const string SectionName = "AwsPipeline";

    public string? ServiceUrl { get; set; }

    public bool UseLocalEmulator { get; set; }

    [Required]
    public string Region { get; set; } = "us-east-1";

    [Required]
    public string RawInvoicesBucketName { get; set; } = "aws-invoice-automation-raw";

    [Required]
    public string InvoicesTableName { get; set; } = "aws-invoice-automation-invoices";

    [Required]
    public string BatchJobsTableName { get; set; } = "aws-invoice-automation-jobs";

    [Required]
    public string IdempotencyTableName { get; set; } = "aws-invoice-automation-idempotency";

    [Required]
    public string IngestionQueueName { get; set; } = "aws-invoice-automation-ingestion";

    [Required]
    public string DeadLetterQueueName { get; set; } = "aws-invoice-automation-dlq";

    public string? IngestionQueueUrl { get; set; }

    public string? DeadLetterQueueUrl { get; set; }

    [Range(1024, 5 * 1024 * 1024)]
    public long MaxBatchFileSizeBytes { get; set; } = 5 * 1024 * 1024;

    [Range(1024, 50 * 1024 * 1024)]
    public long MaxWorkerBatchFileSizeBytes { get; set; } = 25 * 1024 * 1024;

    public string? CursorSigningKey { get; set; }

    [Range(1, 50_000)]
    public int MaxBatchItems { get; set; } = 5_000;

    [Range(1, 32)]
    public int MaxItemConcurrency { get; set; } = 8;

    [Range(1, 168)]
    public int IdempotencyTtlHours { get; set; } = 24;

    [Range(1, 365)]
    public int BatchJobRetentionDays { get; set; } = 30;

    [Range(1, 60)]
    public int PreSignedUrlExpirationMinutes { get; set; } = 15;

    public bool UseS3EventNotifications { get; set; }

    public bool IsLocalEmulatorEndpoint
    {
        get
        {
            if (UseLocalEmulator)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(ServiceUrl) || !Uri.TryCreate(ServiceUrl, UriKind.Absolute, out Uri? uri))
            {
                return false;
            }

            return uri.IsLoopback
                || string.Equals(uri.Host, "localstack", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Host, "host.docker.internal", StringComparison.OrdinalIgnoreCase);
        }
    }
}
