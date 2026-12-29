namespace InvoiceAutomation.Domain.Exceptions;

public sealed class BatchObjectNotFoundException(string bucketName, string objectKey)
    : Exception($"Batch object 's3://{bucketName}/{objectKey}' was not found.")
{
    public string BucketName { get; } = bucketName;
    public string ObjectKey { get; } = objectKey;
}
