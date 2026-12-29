namespace InvoiceAutomation.Application.Ports;

public interface IObjectStorage
{
    Task UploadJsonAsync(string bucketName, string objectKey, string jsonContent, CancellationToken cancellationToken = default);

    Task<string> DownloadTextAsync(string bucketName, string objectKey, long maxBytes, CancellationToken cancellationToken = default);
}
