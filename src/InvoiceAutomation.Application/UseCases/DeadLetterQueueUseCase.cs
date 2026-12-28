using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;

namespace InvoiceAutomation.Application.UseCases;

public sealed class DeadLetterQueueUseCase(IMessageQueue messageQueue)
{
    public Task<IReadOnlyList<DeadLetterMessage>> InspectAsync(
        int maxMessages = 10,
        CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(maxMessages, 1, 10);
        return messageQueue.InspectDeadLetterAsync(clamped, cancellationToken);
    }

    public Task<DlqRedriveResult> RedriveAsync(
        int maxMessages = 10,
        CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(maxMessages, 1, 50);
        return messageQueue.RedriveDeadLetterAsync(clamped, cancellationToken);
    }
}
