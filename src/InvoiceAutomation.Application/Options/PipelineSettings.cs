namespace InvoiceAutomation.Application.Options;

public sealed class PipelineSettings
{
    public const string SectionName = "Pipeline";

    public string BucketName { get; set; } = "aws-invoice-automation-raw";
    public long MaxBatchFileSizeBytes { get; set; } = 5 * 1024 * 1024;
    public int MaxBatchItems { get; set; } = 5_000;
    public int IdempotencyTtlHours { get; set; } = 24;
}
