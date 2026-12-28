using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Exceptions;

namespace InvoiceAutomation.Infrastructure.Storage;

public sealed class S3ObjectStorage(IAmazonS3 s3Client) : IObjectStorage
{
    public async Task UploadJsonAsync(
        string bucketName,
        string objectKey,
        string jsonContent,
        CancellationToken cancellationToken = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(jsonContent);
        using var stream = new MemoryStream(bytes);

        var request = new PutObjectRequest
        {
            BucketName = bucketName,
            Key = objectKey,
            InputStream = stream,
            ContentType = "application/json",
            AutoCloseStream = false
        };

        await s3Client.PutObjectAsync(request, cancellationToken);
    }

    public async Task<string> DownloadTextAsync(
        string bucketName,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        GetObjectResponse response;
        try
        {
            response = await s3Client.GetObjectAsync(
                new GetObjectRequest
                {
                    BucketName = bucketName,
                    Key = objectKey
                },
                cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound
            || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.Ordinal))
        {
            throw new BatchObjectNotFoundException(bucketName, objectKey);
        }

        using (response)
        {
            if (response.ContentLength > maxBytes)
            {
                throw new DomainValidationException(
                    "file",
                    $"S3 object '{objectKey}' ({response.ContentLength} bytes) exceeds maximum allowed limit of {maxBytes} bytes.");
            }

            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            long totalRead = 0;

            int read;
            while ((read = await response.ResponseStream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new DomainValidationException(
                        "file",
                        $"S3 object '{objectKey}' exceeded maximum allowed limit of {maxBytes} bytes while streaming.");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }
}
