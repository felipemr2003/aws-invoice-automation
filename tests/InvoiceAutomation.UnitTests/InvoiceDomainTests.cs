using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Domain.Exceptions;
using Xunit;

namespace InvoiceAutomation.UnitTests;

public sealed class InvoiceDomainTests
{
    [Fact]
    public void Create_WithValidData_NormalizesAndCreatesInvoice()
    {
        Invoice invoice = Invoice.Create(
            "  INV-001  ",
            " CUST-01 ",
            " Acme Corp ",
            1250.50m,
            "brl",
            new DateOnly(2026, 12, 20),
            taxId: " 12345678000190 ");

        Assert.Equal("INV-001", invoice.InvoiceId);
        Assert.Equal("CUST-01", invoice.CustomerId);
        Assert.Equal("Acme Corp", invoice.CustomerName);
        Assert.Equal(1250.50m, invoice.Amount);
        Assert.Equal("BRL", invoice.Currency);
        Assert.Equal(InvoiceStatus.Processed, invoice.Status);
        Assert.Equal("12345678000190", invoice.TaxId);
    }

    [Theory]
    [InlineData("", "CUST-01", "Acme", 10, "BRL", "invoiceId")]
    [InlineData("INV 001", "CUST-01", "Acme", 10, "BRL", "invoiceId")]
    [InlineData("INV-001", "", "Acme", 10, "BRL", "customerId")]
    [InlineData("INV-001", "CUST-01", "A", 10, "BRL", "customerName")]
    [InlineData("INV-001", "CUST-01", "Acme", 0, "BRL", "amount")]
    [InlineData("INV-001", "CUST-01", "Acme", -5, "BRL", "amount")]
    [InlineData("INV-001", "CUST-01", "Acme", 10.123, "BRL", "amount")]
    [InlineData("INV-001", "CUST-01", "Acme", 10, "XYZ", "currency")]
    public void Create_WithInvalidField_ThrowsDomainValidationException(
        string invoiceId,
        string customerId,
        string customerName,
        decimal amount,
        string currency,
        string expectedErrorField)
    {
        DomainValidationException ex = Assert.Throws<DomainValidationException>(() =>
            Invoice.Create(invoiceId, customerId, customerName, amount, currency, new DateOnly(2026, 12, 20)));

        Assert.True(ex.Errors.ContainsKey(expectedErrorField));
    }

    [Fact]
    public void Create_WithFarFutureIssuedDate_ThrowsDomainValidationException()
    {
        DateTimeOffset fixedNow = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        DomainValidationException ex = Assert.Throws<DomainValidationException>(() =>
            Invoice.Create("INV-FUTURE", "CUST-01", "Acme", 100m, "BRL", new DateOnly(2027, 1, 15), createdAtUtc: fixedNow));

        Assert.True(ex.Errors.ContainsKey("issuedAt"));
    }
}
