namespace InvoiceAutomation.Domain.Entities;

public sealed record DeadLetterMessage(
    string MessageId,
    string ReceiptHandle,
    string Body,
    int ApproximateReceiveCount,
    DateTimeOffset? SentAtUtc);
