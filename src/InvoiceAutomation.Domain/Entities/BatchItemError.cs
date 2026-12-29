namespace InvoiceAutomation.Domain.Entities;

public sealed record BatchItemError(
    int ItemIndex,
    string? InvoiceId,
    string ErrorCode,
    string Message);
