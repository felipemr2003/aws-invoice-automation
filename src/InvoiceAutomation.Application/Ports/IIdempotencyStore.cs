using InvoiceAutomation.Application.Models;

namespace InvoiceAutomation.Application.Ports;

public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default);

    Task SaveAsync(IdempotencyRecord record, CancellationToken cancellationToken = default);
}
