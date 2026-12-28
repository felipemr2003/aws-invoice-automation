using Amazon.Lambda.SQSEvents;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using Microsoft.Extensions.Logging;

namespace InvoiceAutomation.Worker;

public sealed class LocalQueueWorkerRunner(
    IMessageQueue messageQueue,
    InvoiceBatchFunction function,
    ILogger<LocalQueueWorkerRunner> logger)
{
    private const int MaxPollIterations = 100;

    public async Task<WorkerPollSummary> DrainOnceAsync(CancellationToken cancellationToken = default)
    {
        int totalReceived = 0;
        int totalSucceeded = 0;
        int totalFailed = 0;
        var seenFailedIds = new HashSet<string>(StringComparer.Ordinal);

        for (int poll = 0; poll < MaxPollIterations && !cancellationToken.IsCancellationRequested; poll++)
        {
            IReadOnlyList<QueueMessageEnvelope> messages = await messageQueue.ReceiveMessagesAsync(
                maxMessages: 10,
                waitTimeSeconds: 0,
                cancellationToken);

            if (messages.Count == 0)
            {
                break;
            }

            List<QueueMessageEnvelope> toProcess = [.. messages.Where(m => !seenFailedIds.Contains(m.MessageId))];
            if (toProcess.Count == 0)
            {
                break;
            }

            totalReceived += toProcess.Count;

            var sqsEvent = new SQSEvent
            {
                Records =
                [
                    .. toProcess.Select(m => new SQSEvent.SQSMessage
                    {
                        MessageId = m.MessageId,
                        ReceiptHandle = m.ReceiptHandle,
                        Body = m.Body
                    })
                ]
            };

            SQSBatchResponse response = await function.ProcessBatchAsync(sqsEvent, context: null, cancellationToken);
            HashSet<string> failedIds =
                [.. (response.BatchItemFailures ?? []).Select(f => f.ItemIdentifier)];

            foreach (QueueMessageEnvelope message in toProcess)
            {
                if (failedIds.Contains(message.MessageId))
                {
                    seenFailedIds.Add(message.MessageId);
                    totalFailed++;
                    logger.LogWarning("Leaving failed message {MessageId} in queue for retry.", message.MessageId);
                    continue;
                }

                // Always delete already-processed messages even if shutdown was requested mid-batch
                await messageQueue.DeleteMessageAsync(message.ReceiptHandle, CancellationToken.None);
                totalSucceeded++;
            }
        }

        return new WorkerPollSummary(totalReceived, totalSucceeded, totalFailed);
    }
}

public sealed record WorkerPollSummary(int Received, int Succeeded, int Failed);
