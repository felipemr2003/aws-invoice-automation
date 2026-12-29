using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Domain.Entities;

namespace InvoiceAutomation.Application.Ports;

public interface IMessageQueue
{
    Task EnqueueBatchJobAsync(BatchIngestionMessage message, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<QueueMessageEnvelope>> ReceiveMessagesAsync(int maxMessages = 10, int waitTimeSeconds = 1, CancellationToken cancellationToken = default);

    Task DeleteMessageAsync(string receiptHandle, CancellationToken cancellationToken = default);

    Task SendToDeadLetterAsync(string payloadJson, string reason, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DeadLetterMessage>> InspectDeadLetterAsync(int maxMessages = 10, CancellationToken cancellationToken = default);

    Task<DlqRedriveResult> RedriveDeadLetterAsync(int maxMessages = 10, CancellationToken cancellationToken = default);
}
