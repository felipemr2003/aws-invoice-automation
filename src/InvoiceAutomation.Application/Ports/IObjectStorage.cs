namespace InvoiceAutomation.Application.Ports;

public sealed record DownloadedBatchObject(
    string Content,
    IReadOnlyDictionary<string, string> Metadata);

public interface IObjectStorage
{
    Task UploadJsonAsync(
        string bucketName,
        string objectKey,
        string jsonContent,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    Task<string> DownloadTextAsync(
        string bucketName,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken = default);

    async Task<DownloadedBatchObject> DownloadWithMetadataAsync(
        string bucketName,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        string content = await DownloadTextAsync(bucketName, objectKey, maxBytes, cancellationToken);
        return new DownloadedBatchObject(content, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    string GeneratePreSignedUploadUrl(
        string bucketName,
        string objectKey,
        string contentType,
        TimeSpan expiresIn,
        IReadOnlyDictionary<string, string>? metadata = null);
}
