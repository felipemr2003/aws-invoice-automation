namespace InvoiceAutomation.Application.Options;

public sealed class PipelineSettings
{
    public const string SectionName = "Pipeline";

    public string BucketName { get; set; } = "aws-invoice-automation-raw";
    public long MaxBatchFileSizeBytes { get; set; } = 5 * 1024 * 1024;
    public long MaxWorkerBatchFileSizeBytes { get; set; } = 25 * 1024 * 1024;
    public int MaxBatchItems { get; set; } = 5_000;
    public int MaxItemConcurrency { get; set; } = 8;
    public int IdempotencyTtlHours { get; set; } = 24;
    public int BatchJobRetentionDays { get; set; } = 30;
    public int PreSignedUrlExpirationMinutes { get; set; } = 15;

    /// <summary>
    /// When true (AWS production with S3 Event Notification -> SQS), UploadBatchUseCase relies on S3
    /// to trigger SQS instead of publishing a duplicate BatchIngestionMessage directly.
    /// </summary>
    public bool UseS3EventNotifications { get; set; }
}
