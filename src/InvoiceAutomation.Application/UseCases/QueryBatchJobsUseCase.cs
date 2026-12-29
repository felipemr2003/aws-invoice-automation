using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;

namespace InvoiceAutomation.Application.UseCases;

public sealed class QueryBatchJobsUseCase(IBatchJobRepository batchJobRepository)
{
    public async Task<BatchJobDto?> GetByIdAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return null;
        }

        BatchJob? job = await batchJobRepository.GetByIdAsync(jobId.Trim(), cancellationToken);
        return job is null ? null : BatchJobDto.FromEntity(job);
    }

    public async Task<IReadOnlyList<BatchJobDto>> ListRecentAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        IReadOnlyList<BatchJob> jobs = await batchJobRepository.ListRecentAsync(clampedLimit, cancellationToken);
        return [.. jobs.Select(BatchJobDto.FromEntity)];
    }
}
