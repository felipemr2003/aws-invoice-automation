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

    public async Task<IReadOnlyList<InvoiceDto>> QueryAsync(
        InvoiceQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(filter.Limit, 1, 200);
        IReadOnlyList<Invoice> items;

        if (!string.IsNullOrWhiteSpace(filter.CustomerId))
        {
            items = await invoiceRepository.QueryByCustomerAsync(
                filter.CustomerId.Trim(),
                filter.Status,
                clampedLimit,
                cancellationToken);
        }
        else if (filter.Status.HasValue)
        {
            items = await invoiceRepository.QueryByStatusAsync(filter.Status.Value, clampedLimit, cancellationToken);
        }
        else
        {
            items = await invoiceRepository.ListRecentAsync(clampedLimit, cancellationToken);
        }

        return [.. items.Select(InvoiceDto.FromEntity)];
    }
}
