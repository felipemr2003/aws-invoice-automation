namespace InvoiceAutomation.Domain.Exceptions;

public sealed class InvoiceNotFoundException(string invoiceId)
    : Exception($"Invoice '{invoiceId}' was not found.")
{
    public string InvoiceId { get; } = invoiceId;
}
