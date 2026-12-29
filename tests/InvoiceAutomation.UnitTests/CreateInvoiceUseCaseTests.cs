using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace InvoiceAutomation.UnitTests;

public sealed class CreateInvoiceUseCaseTests
{
    private readonly IInvoiceRepository _invoiceRepo = Substitute.For<IInvoiceRepository>();
    private readonly IIdempotencyStore _idempotencyStore = Substitute.For<IIdempotencyStore>();
    private readonly CreateInvoiceUseCase _sut;

    public CreateInvoiceUseCaseTests()
    {
        _sut = new CreateInvoiceUseCase(
            _invoiceRepo,
            _idempotencyStore,
            new PipelineSettings(),
            NullLogger<CreateInvoiceUseCase>.Instance);
    }

    [Fact]
    public async Task ExecuteAsync_NewInvoiceWithIdempotencyKey_UsesAtomicTransaction()
    {
        _invoiceRepo.TryInsertWithIdempotencyAsync(
                Arg.Any<Invoice>(),
                Arg.Any<IdempotencyRecord>(),
                Arg.Any<CancellationToken>())
            .Returns(AtomicInsertOutcome.Inserted);

        var request = new CreateInvoiceRequest("INV-100", "CUST-1", "Acme", 250.00m, "BRL", new DateOnly(2026, 12, 20));

        CreateInvoiceResult result = await _sut.ExecuteAsync(request, "idem-key-1");

        Assert.False(result.IsIdempotentReplay);
        Assert.Equal("INV-100", result.Invoice.InvoiceId);
        await _invoiceRepo.Received(1).TryInsertWithIdempotencyAsync(
            Arg.Is<Invoice>(i => i.InvoiceId == "INV-100"),
            Arg.Is<IdempotencyRecord>(r => r.IdempotencyKey == "idem-key-1" && r.InvoiceId == "INV-100"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_SameIdempotencyKeyAndSamePayload_ReturnsReplay()
    {
        var request = new CreateInvoiceRequest("INV-100", "CUST-1", "Acme", 250.00m, "BRL", new DateOnly(2026, 12, 20));
        IdempotencyRecord? capturedRecord = null;

        _invoiceRepo.TryInsertWithIdempotencyAsync(
                Arg.Any<Invoice>(),
                Arg.Do<IdempotencyRecord>(r => capturedRecord = r),
                Arg.Any<CancellationToken>())
            .Returns(AtomicInsertOutcome.Inserted, AtomicInsertOutcome.IdempotencyKeyExists);

        await _sut.ExecuteAsync(request, "idem-key-1");
        Assert.NotNull(capturedRecord);

        _idempotencyStore.GetAsync("idem-key-1", Arg.Any<CancellationToken>()).Returns(capturedRecord);
        _invoiceRepo.GetByIdAsync("INV-100", Arg.Any<CancellationToken>())
            .Returns(Invoice.Create("INV-100", "CUST-1", "Acme", 250.00m, "BRL", new DateOnly(2026, 12, 20)));

        CreateInvoiceResult replay = await _sut.ExecuteAsync(request, "idem-key-1");

        Assert.True(replay.IsIdempotentReplay);
        Assert.Equal("INV-100", replay.Invoice.InvoiceId);
    }

    [Fact]
    public async Task ExecuteAsync_SameIdempotencyKeyDifferentPayload_ThrowsIdempotencyConflictException()
    {
        var second = new CreateInvoiceRequest("INV-100", "CUST-1", "Acme", 999.00m, "BRL", new DateOnly(2026, 12, 20));

        _invoiceRepo.TryInsertWithIdempotencyAsync(
                Arg.Any<Invoice>(),
                Arg.Any<IdempotencyRecord>(),
                Arg.Any<CancellationToken>())
            .Returns(AtomicInsertOutcome.IdempotencyKeyExists);

        _idempotencyStore.GetAsync("idem-key-1", Arg.Any<CancellationToken>())
            .Returns(new IdempotencyRecord("idem-key-1", "different-hash", "INV-100", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));

        await Assert.ThrowsAsync<IdempotencyConflictException>(() => _sut.ExecuteAsync(second, "idem-key-1"));
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateInvoiceWithoutIdempotencyKey_ThrowsDuplicateInvoiceException()
    {
        _invoiceRepo.TryInsertAsync(Arg.Any<Invoice>(), Arg.Any<CancellationToken>()).Returns(false);
        var request = new CreateInvoiceRequest("INV-DUP", "CUST-1", "Acme", 100.00m, "BRL", new DateOnly(2026, 12, 20));

        await Assert.ThrowsAsync<DuplicateInvoiceException>(() => _sut.ExecuteAsync(request));
    }

    [Theory]
    [InlineData("invalid key with spaces")]
    [InlineData("key\r\nheader-injection")]
    public async Task ExecuteAsync_WithInvalidIdempotencyKey_ThrowsDomainValidationException(string badKey)
    {
        var request = new CreateInvoiceRequest("INV-100", "CUST-1", "Acme", 100.00m, "BRL", new DateOnly(2026, 12, 20));

        DomainValidationException ex = await Assert.ThrowsAsync<DomainValidationException>(() => _sut.ExecuteAsync(request, badKey));
        Assert.True(ex.Errors.ContainsKey("idempotencyKey"));
    }
}
