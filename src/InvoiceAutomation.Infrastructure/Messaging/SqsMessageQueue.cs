using System.Globalization;
using System.Text;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure.Messaging;

public sealed class SqsMessageQueue(
    IAmazonSQS sqsClient,
    IOptions<AwsPipelineOptions> options,
    ILogger<SqsMessageQueue> logger) : IMessageQueue, IDisposable
{
    private const int MaxSqsPayloadBytes = 200 * 1024;
    private readonly AwsPipelineOptions _options = options.Value;
    private readonly SemaphoreSlim _urlLock = new(1, 1);
    private volatile string? _ingestionQueueUrl;
    private volatile string? _dlqUrl;

    public async Task EnqueueBatchJobAsync(BatchIngestionMessage message, CancellationToken cancellationToken = default)
    {
        string queueUrl = await GetIngestionQueueUrlAsync(cancellationToken);
        string body = JsonSerializer.Serialize(message);

        await sqsClient.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = body,
                MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
                {
                    ["CorrelationId"] = new() { DataType = "String", StringValue = message.CorrelationId }
                }
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<QueueMessageEnvelope>> ReceiveMessagesAsync(
        int maxMessages = 10,
        int waitTimeSeconds = 1,
        CancellationToken cancellationToken = default)
    {
        string queueUrl = await GetIngestionQueueUrlAsync(cancellationToken);
        ReceiveMessageResponse response = await sqsClient.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = queueUrl,
                MaxNumberOfMessages = Math.Clamp(maxMessages, 1, 10),
                WaitTimeSeconds = Math.Clamp(waitTimeSeconds, 0, 20),
                MessageSystemAttributeNames = ["All"]
            },
            cancellationToken);

        return
        [
            .. response.Messages.Select(m => new QueueMessageEnvelope(m.MessageId, m.ReceiptHandle, m.Body))
        ];
    }

    public async Task DeleteMessageAsync(string receiptHandle, CancellationToken cancellationToken = default)
    {
        string queueUrl = await GetIngestionQueueUrlAsync(cancellationToken);
        await sqsClient.DeleteMessageAsync(queueUrl, receiptHandle, cancellationToken);
    }

    public async Task SendToDeadLetterAsync(
        string payloadJson,
        string reason,
        CancellationToken cancellationToken = default)
    {
        string dlqUrl = await GetDlqUrlAsync(cancellationToken);
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "Unknown failure" : reason.Trim();
        if (safeReason.Length > 256)
        {
            safeReason = safeReason[..256];
        }

        string safeBody = TruncateUtf8Payload(payloadJson ?? string.Empty, MaxSqsPayloadBytes);

        await sqsClient.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = dlqUrl,
                MessageBody = safeBody,
                MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
                {
                    ["FailureReason"] = new()
                    {
                        DataType = "String",
                        StringValue = safeReason
                    }
                }
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<DeadLetterMessage>> InspectDeadLetterAsync(
        int maxMessages = 10,
        CancellationToken cancellationToken = default)
    {
        string dlqUrl = await GetDlqUrlAsync(cancellationToken);
        ReceiveMessageResponse response = await sqsClient.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = dlqUrl,
                MaxNumberOfMessages = Math.Clamp(maxMessages, 1, 10),
                WaitTimeSeconds = 0,
                VisibilityTimeout = 5,
                MessageSystemAttributeNames = ["ApproximateReceiveCount", "SentTimestamp"]
            },
            cancellationToken);

        var result = new List<DeadLetterMessage>(response.Messages.Count);
        foreach (Message msg in response.Messages)
        {
            int receiveCount = msg.Attributes.TryGetValue("ApproximateReceiveCount", out string? countStr)
                && int.TryParse(countStr, CultureInfo.InvariantCulture, out int parsedCount)
                ? parsedCount
                : 1;

            DateTimeOffset? sentAt = msg.Attributes.TryGetValue("SentTimestamp", out string? tsStr)
                && long.TryParse(tsStr, CultureInfo.InvariantCulture, out long ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : null;

            result.Add(new DeadLetterMessage(msg.MessageId, msg.ReceiptHandle, msg.Body, receiveCount, sentAt));
        }

        return result;
    }

    public async Task<DlqRedriveResult> RedriveDeadLetterAsync(
        int maxMessages = 10,
        CancellationToken cancellationToken = default)
    {
        string dlqUrl = await GetDlqUrlAsync(cancellationToken);
        string ingestionQueueUrl = await GetIngestionQueueUrlAsync(cancellationToken);

        var redrivenIds = new List<string>();
        int skipped = 0;
        int remaining = Math.Clamp(maxMessages, 1, 50);

        while (remaining > 0)
        {
            ReceiveMessageResponse response = await sqsClient.ReceiveMessageAsync(
                new ReceiveMessageRequest
                {
                    QueueUrl = dlqUrl,
                    MaxNumberOfMessages = Math.Min(10, remaining),
                    WaitTimeSeconds = 0,
                    VisibilityTimeout = 30
                },
                cancellationToken);

            if (response.Messages.Count == 0)
            {
                break;
            }

            foreach (Message msg in response.Messages)
            {
                remaining--;
                if (!TryBuildRedrivePayload(msg.Body, out string redriveBody))
                {
                    skipped++;
                    logger.LogWarning("Skipping non-redrivable DLQ message {MessageId}.", msg.MessageId);
                    continue;
                }

                await sqsClient.SendMessageAsync(
                    new SendMessageRequest
                    {
                        QueueUrl = ingestionQueueUrl,
                        MessageBody = redriveBody
                    },
                    cancellationToken);

                await sqsClient.DeleteMessageAsync(dlqUrl, msg.ReceiptHandle, cancellationToken);
                redrivenIds.Add(msg.MessageId);
            }
        }

        logger.LogInformation(
            "DLQ redrive finished: redriven={Redriven}, skipped={Skipped}.",
            redrivenIds.Count,
            skipped);

        return new DlqRedriveResult(redrivenIds.Count, skipped, redrivenIds);
    }

    public static bool TryBuildRedrivePayload(string body, out string redriveBody)
    {
        redriveBody = string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // Never redrive quarantined per-item or permanent file-failure diagnostic envelopes as full-file batch jobs.
            string? envelopeType = TryReadString(root, "type");
            if (string.Equals(envelopeType, "BATCH_ITEM_FAILURE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(envelopeType, "BATCH_FILE_FAILURE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (root.TryGetProperty("Records", out _))
            {
                redriveBody = body;
                return true;
            }

            string? bucket = TryReadString(root, "bucketName");
            string? key = TryReadString(root, "objectKey");
            if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            string jobId = TryReadString(root, "jobId") ?? $"JOB-{Guid.NewGuid():N}"[..20];
            string correlationId = TryReadString(root, "correlationId") ?? Guid.NewGuid().ToString("N");
            redriveBody = JsonSerializer.Serialize(new BatchIngestionMessage(jobId, bucket, key, correlationId));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string TruncateUtf8Payload(string payload, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(payload) <= maxBytes)
        {
            return payload;
        }

        string safePreview = payload.Length > 4096 ? payload[..4096] : payload;
        return JsonSerializer.Serialize(new
        {
            truncated = true,
            originalByteLength = Encoding.UTF8.GetByteCount(payload),
            preview = safePreview
        });
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private async Task<string> GetIngestionQueueUrlAsync(CancellationToken cancellationToken)
    {
        if (_ingestionQueueUrl is not null)
        {
            return _ingestionQueueUrl;
        }

        if (!string.IsNullOrWhiteSpace(_options.IngestionQueueUrl))
        {
            _ingestionQueueUrl = _options.IngestionQueueUrl;
            return _ingestionQueueUrl;
        }

        await _urlLock.WaitAsync(cancellationToken);
        try
        {
            _ingestionQueueUrl ??= (await sqsClient.GetQueueUrlAsync(_options.IngestionQueueName, cancellationToken)).QueueUrl;
            return _ingestionQueueUrl;
        }
        finally
        {
            _urlLock.Release();
        }
    }

    private async Task<string> GetDlqUrlAsync(CancellationToken cancellationToken)
    {
        if (_dlqUrl is not null)
        {
            return _dlqUrl;
        }

        if (!string.IsNullOrWhiteSpace(_options.DeadLetterQueueUrl))
        {
            _dlqUrl = _options.DeadLetterQueueUrl;
            return _dlqUrl;
        }

        await _urlLock.WaitAsync(cancellationToken);
        try
        {
            _dlqUrl ??= (await sqsClient.GetQueueUrlAsync(_options.DeadLetterQueueName, cancellationToken)).QueueUrl;
            return _dlqUrl;
        }
        finally
        {
            _urlLock.Release();
        }
    }

    public void Dispose()
    {
        _urlLock.Dispose();
    }
}
