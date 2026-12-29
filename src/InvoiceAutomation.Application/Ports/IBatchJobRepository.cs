using InvoiceAutomation.Domain.Entities;

namespace InvoiceAutomation.Application.Ports;

public interface IBatchJobRepository
{
    Task SaveAsync(BatchJob job, CancellationToken cancellationToken = default);

    Task<BatchJob?> GetByIdAsync(string jobId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BatchJob>> ListRecentAsync(int limit = 50, CancellationToken cancellationToken = default);
}
