using System.Globalization;
using System.Text.RegularExpressions;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Domain.Exceptions;

namespace InvoiceAutomation.Domain.Entities;

public sealed partial class Invoice
{
    private static readonly HashSet<string> SupportedCurrencies =
        new(StringComparer.Ordinal) { "BRL", "USD", "EUR", "GBP" };

    private static readonly DateOnly MinIssuedDate = new(1970, 1, 1);

    public string InvoiceId { get; }
    public string CustomerId { get; }
    public string CustomerName { get; }
    public decimal Amount { get; }
    public string Currency { get; }
    public DateOnly IssuedAt { get; }
    public InvoiceStatus Status { get; }
    public string? TaxId { get; }
    public string? SourceFile { get; }
    public string? BatchJobId { get; }
    public DateTimeOffset CreatedAtUtc { get; }

    private Invoice(
        string invoiceId,
        string customerId,
        string customerName,
        decimal amount,
        string currency,
        DateOnly issuedAt,
        InvoiceStatus status,
        string? taxId,
        string? sourceFile,
        string? batchJobId,
        DateTimeOffset createdAtUtc)
    {
        InvoiceId = invoiceId;
        CustomerId = customerId;
        CustomerName = customerName;
        Amount = amount;
        Currency = currency;
        IssuedAt = issuedAt;
        Status = status;
        TaxId = taxId;
        SourceFile = sourceFile;
        BatchJobId = batchJobId;
        CreatedAtUtc = createdAtUtc;
    }

    public static Invoice Create(
        string? invoiceId,
        string? customerId,
        string? customerName,
        decimal amount,
        string? currency,
        DateOnly issuedAt,
        string? taxId = null,
        string? sourceFile = null,
        string? batchJobId = null,
        DateTimeOffset? createdAtUtc = null,
        InvoiceStatus status = InvoiceStatus.Processed)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        string normalizedId = (invoiceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            AddError(errors, "invoiceId", "Invoice ID is required.");
        }
        else if (normalizedId.Length is < 3 or > 64 || !InvoiceIdRegex().IsMatch(normalizedId))
        {
            AddError(errors, "invoiceId", "Invoice ID must be 3-64 characters and contain only letters, digits, hyphens, or underscores.");
        }

        string normalizedCustomerId = (customerId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedCustomerId))
        {
            AddError(errors, "customerId", "Customer ID is required.");
        }
        else if (normalizedCustomerId.Length is < 2 or > 100)
        {
            AddError(errors, "customerId", "Customer ID must be between 2 and 100 characters.");
        }

        string normalizedCustomerName = (customerName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedCustomerName))
        {
            AddError(errors, "customerName", "Customer name is required.");
        }
        else if (normalizedCustomerName.Length is < 2 or > 200)
        {
            AddError(errors, "customerName", "Customer name must be between 2 and 200 characters.");
        }

        if (amount <= 0m || amount > 999_999_999.99m)
        {
            AddError(errors, "amount", "Amount must be greater than 0 and at most 999,999,999.99.");
        }
        else if (decimal.Round(amount, 2) != amount)
        {
            AddError(errors, "amount", "Amount cannot have more than 2 decimal places.");
        }

        string normalizedCurrency = string.IsNullOrWhiteSpace(currency)
            ? "BRL"
            : currency.Trim().ToUpperInvariant();
        if (!SupportedCurrencies.Contains(normalizedCurrency))
        {
            AddError(errors, "currency", $"Currency '{normalizedCurrency}' is not supported. Allowed values: {string.Join(", ", SupportedCurrencies)}.");
        }

        DateTimeOffset nowUtc = createdAtUtc ?? DateTimeOffset.UtcNow;
        DateOnly maxIssuedDate = DateOnly.FromDateTime(nowUtc.UtcDateTime.AddDays(1));
        if (issuedAt < MinIssuedDate || issuedAt > maxIssuedDate)
        {
            AddError(
                errors,
                "issuedAt",
                $"Issued date must be between {MinIssuedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} and {maxIssuedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.");
        }

        string? normalizedTaxId = string.IsNullOrWhiteSpace(taxId) ? null : taxId.Trim();
        if (normalizedTaxId is not null && normalizedTaxId.Length > 32)
        {
            AddError(errors, "taxId", "Tax ID must be at most 32 characters.");
        }

        if (errors.Count > 0)
        {
            throw new DomainValidationException(
                errors.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray(), StringComparer.Ordinal));
        }

        return new Invoice(
            normalizedId,
            normalizedCustomerId,
            normalizedCustomerName,
            decimal.Round(amount, 2),
            normalizedCurrency,
            issuedAt,
            status,
            normalizedTaxId,
            string.IsNullOrWhiteSpace(sourceFile) ? null : sourceFile.Trim(),
            string.IsNullOrWhiteSpace(batchJobId) ? null : batchJobId.Trim(),
            nowUtc);
    }

    public static Invoice Rehydrate(
        string invoiceId,
        string customerId,
        string customerName,
        decimal amount,
        string currency,
        DateOnly issuedAt,
        InvoiceStatus status,
        string? taxId,
        string? sourceFile,
        string? batchJobId,
        DateTimeOffset createdAtUtc)
    {
        return new Invoice(
            invoiceId,
            customerId,
            customerName,
            amount,
            currency,
            issuedAt,
            status,
            taxId,
            sourceFile,
            batchJobId,
            createdAtUtc);
    }

    private static void AddError(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out List<string>? list))
        {
            list = [];
            errors[field] = list;
        }

        list.Add(message);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex InvoiceIdRegex();
}
