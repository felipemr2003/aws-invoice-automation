using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;

namespace InvoiceAutomation.Application.Ports;

public interface IInvoiceRepository
{
    /// <summary>
    /// Inserts the invoice atomically if it does not already exist.
    /// Returns true if inserted, false if an invoice with the same ID already exists.
    /// </summary>
    Task<bool> TryInsertAsync(Invoice invoice, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically inserts both the invoice and its idempotency record in a single transaction.
    /// </summary>
    Task<AtomicInsertOutcome> TryInsertWithIdempotencyAsync(
        Invoice invoice,
        IdempotencyRecord idempotencyRecord,
        CancellationToken cancellationToken = default);

    Task<Invoice?> GetByIdAsync(string invoiceId, CancellationToken cancellationToken = default);

    Task<PagedResult<Invoice>> QueryByCustomerAsync(
        string customerId,
        InvoiceStatus? status = null,
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default);

    Task<PagedResult<Invoice>> QueryByStatusAsync(
        InvoiceStatus status,
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default);

    Task<PagedResult<Invoice>> ListRecentAsync(
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default);
}
