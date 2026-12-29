using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace InvoiceAutomation.Application.UseCases;

public sealed partial class CreateInvoiceUseCase(
    IInvoiceRepository invoiceRepository,
    IIdempotencyStore idempotencyStore,
    PipelineSettings settings,
    ILogger<CreateInvoiceUseCase> logger)
{
    public async Task<CreateInvoiceResult> ExecuteAsync(
        CreateInvoiceRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        Invoice invoice = Invoice.Create(
            request.InvoiceId,
            request.CustomerId,
            request.CustomerName,
            request.Amount,
            request.Currency,
            request.IssuedAt,
            request.TaxId);

        string? normalizedKey = NormalizeAndValidateIdempotencyKey(idempotencyKey);
        if (normalizedKey is null)
        {
            bool inserted = await invoiceRepository.TryInsertAsync(invoice, cancellationToken);
            if (!inserted)
            {
                throw new DuplicateInvoiceException(invoice.InvoiceId);
            }

            LogCreated(invoice);
            return new CreateInvoiceResult(InvoiceDto.FromEntity(invoice), IsIdempotentReplay: false);
        }

        string requestHash = ComputeRequestHash(invoice);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var idempotencyRecord = new IdempotencyRecord(
            normalizedKey,
            requestHash,
            invoice.InvoiceId,
            now,
            now.AddHours(Math.Max(1, settings.IdempotencyTtlHours)).ToUnixTimeSeconds());

        AtomicInsertOutcome outcome = await invoiceRepository.TryInsertWithIdempotencyAsync(
            invoice,
            idempotencyRecord,
            cancellationToken);

        if (outcome == AtomicInsertOutcome.Inserted)
        {
            LogCreated(invoice);
            return new CreateInvoiceResult(InvoiceDto.FromEntity(invoice), IsIdempotentReplay: false);
        }

        if (outcome == AtomicInsertOutcome.IdempotencyKeyExists)
        {
            IdempotencyRecord? existing = await idempotencyStore.GetAsync(normalizedKey, cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    logger.LogWarning(
                        "Idempotency conflict detected for key {IdempotencyKey} and invoice {InvoiceId}.",
                        normalizedKey,
                        invoice.InvoiceId);
                    throw new IdempotencyConflictException(normalizedKey);
                }

                Invoice? existingInvoice = await invoiceRepository.GetByIdAsync(existing.InvoiceId, cancellationToken);
                if (existingInvoice is not null)
                {
                    logger.LogInformation(
                        "Returning idempotent replay for key {IdempotencyKey} and invoice {InvoiceId}.",
                        normalizedKey,
                        existingInvoice.InvoiceId);
                    return new CreateInvoiceResult(InvoiceDto.FromEntity(existingInvoice), IsIdempotentReplay: true);
                }
            }

            throw new IdempotencyConflictException(normalizedKey);
        }

        throw new DuplicateInvoiceException(invoice.InvoiceId);
    }

    private void LogCreated(Invoice invoice)
    {
        logger.LogInformation(
            "Invoice {InvoiceId} created for customer {CustomerId} ({Amount} {Currency}).",
            invoice.InvoiceId,
            invoice.CustomerId,
            invoice.Amount,
            invoice.Currency);
    }

    private static string? NormalizeAndValidateIdempotencyKey(string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        string trimmed = idempotencyKey.Trim();
        if (trimmed.Length > 128 || !IdempotencyKeyRegex().IsMatch(trimmed))
        {
            throw new DomainValidationException(
                "idempotencyKey",
                "Idempotency-Key must be 1-128 printable ASCII characters (letters, digits, '.', '_', '-', ':').");
        }

        return trimmed;
    }

    private static string ComputeRequestHash(Invoice invoice)
    {
        string canonicalJson = JsonSerializer.Serialize(new
        {
            invoice.InvoiceId,
            invoice.CustomerId,
            invoice.CustomerName,
            Amount = invoice.Amount.ToString("F2", CultureInfo.InvariantCulture),
            invoice.Currency,
            IssuedAt = invoice.IssuedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TaxId = invoice.TaxId ?? string.Empty
        });

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson));
        return Convert.ToHexStringLower(hashBytes);
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyKeyRegex();
}
