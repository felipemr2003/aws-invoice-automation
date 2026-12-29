using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;

namespace InvoiceAutomation.Application.UseCases;

public sealed class QueryInvoicesUseCase(IInvoiceRepository invoiceRepository)
{
    public async Task<InvoiceDto?> GetByIdAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(invoiceId))
        {
            return null;
        }

        Invoice? invoice = await invoiceRepository.GetByIdAsync(invoiceId.Trim(), cancellationToken);
        return invoice is null ? null : InvoiceDto.FromEntity(invoice);
    }

    public async Task<PagedResult<InvoiceDto>> QueryAsync(
        InvoiceQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(filter.Limit, 1, 200);
        PagedResult<Invoice> page;

        if (!string.IsNullOrWhiteSpace(filter.CustomerId))
        {
            page = await invoiceRepository.QueryByCustomerAsync(
                filter.CustomerId.Trim(),
                filter.Status,
                clampedLimit,
                filter.NextToken,
                cancellationToken);
        }
        else if (filter.Status.HasValue)
        {
            page = await invoiceRepository.QueryByStatusAsync(
                filter.Status.Value,
                clampedLimit,
                filter.NextToken,
                cancellationToken);
        }
        else
        {
            page = await invoiceRepository.ListRecentAsync(
                clampedLimit,
                filter.NextToken,
                cancellationToken);
        }

        return new PagedResult<InvoiceDto>(
            [.. page.Items.Select(InvoiceDto.FromEntity)],
            page.NextToken);
    }
}
