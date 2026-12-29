namespace InvoiceAutomation.Domain.Exceptions;

public sealed class DuplicateInvoiceException(string invoiceId)
    : Exception($"Invoice '{invoiceId}' already exists.")
{
    public string InvoiceId { get; } = invoiceId;
}
