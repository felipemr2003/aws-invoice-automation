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

    public async Task<PagedResult<BatchJobDto>> ListRecentAsync(
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        PagedResult<BatchJob> page = await batchJobRepository.ListRecentAsync(clampedLimit, nextToken, cancellationToken);
        return new PagedResult<BatchJobDto>(
            [.. page.Items.Select(BatchJobDto.FromEntity)],
            page.NextToken);
    }
}
