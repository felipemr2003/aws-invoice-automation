using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace InvoiceAutomation.UnitTests;

public sealed class ProcessBatchFileUseCaseTests
{
    private readonly IObjectStorage _storage = Substitute.For<IObjectStorage>();
    private readonly IInvoiceRepository _invoiceRepo = Substitute.For<IInvoiceRepository>();
    private readonly IBatchJobRepository _jobRepo = Substitute.For<IBatchJobRepository>();
    private readonly IMessageQueue _queue = Substitute.For<IMessageQueue>();
    private readonly ProcessBatchFileUseCase _sut;

    public ProcessBatchFileUseCaseTests()
    {
        _sut = new ProcessBatchFileUseCase(
            _storage,
            _invoiceRepo,
            _jobRepo,
            _queue,
            new PipelineSettings { BucketName = "my-bucket" },
            NullLogger<ProcessBatchFileUseCase>.Instance);
    }

    [Fact]
    public async Task ExecuteAsync_HandlesPartialFailuresDuplicatesAndValidItems()
    {
        const string key = "incoming/2026/12/my batch file.json";
        const string json = """
            [
              {"invoiceId":"INV-1","customerId":"C1","customerName":"Alpha","amount":100.50,"currency":"BRL","issuedAt":"2026-12-20"},
              {"invoiceId":"INV-2","customerId":"C1","customerName":"Alpha","amount":200.00,"currency":"BRL","issuedAt":"2026-12-20"},
              {"invoiceId":"INV-BAD","customerId":"C1","customerName":"Alpha","amount":-10,"currency":"BRL","issuedAt":"2026-12-20"}
            ]
            """;

        _storage.DownloadWithMetadataAsync("my-bucket", key, Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new DownloadedBatchObject(json, new Dictionary<string, string>()));
        _invoiceRepo.TryInsertAsync(Arg.Is<Invoice>(i => i.InvoiceId == "INV-1"), Arg.Any<CancellationToken>()).Returns(true);
        _invoiceRepo.TryInsertAsync(Arg.Is<Invoice>(i => i.InvoiceId == "INV-2"), Arg.Any<CancellationToken>()).Returns(false);

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", key, "JOB-TEST-1");

        Assert.Equal(BatchJobStatus.CompletedWithErrors.ToString(), result.Status);
        Assert.Equal(3, result.TotalItems);
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Single(result.Errors);
        Assert.Equal("INV-BAD", result.Errors[0].InvoiceId);

        await _queue.Received(1).SendToDeadLetterAsync(
            Arg.Is<string>(s => s.Contains("INV-BAD", StringComparison.Ordinal)),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _jobRepo.Received(1).SaveAsync(Arg.Any<BatchJob>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("150,75")]
    [InlineData("1,234.56")]
    [InlineData("100-")]
    public async Task ExecuteAsync_RejectsCommaOrMalformedStringAmountsWithoutSilentCorruption(string badAmount)
    {
        const string key = "incoming/2026/12/amounts.json";
        string json = $$"""
            [
              {"invoiceId":"INV-AMT","customerId":"C1","customerName":"Alpha","amount":"{{badAmount}}","currency":"BRL","issuedAt":"2026-12-20"}
            ]
            """;

        _storage.DownloadWithMetadataAsync("my-bucket", key, Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new DownloadedBatchObject(json, new Dictionary<string, string>()));

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", key, "JOB-AMT");

        Assert.Equal(BatchJobStatus.CompletedWithErrors.ToString(), result.Status);
        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal("FORMAT_ERROR", result.Errors[0].ErrorCode);
        await _invoiceRepo.DidNotReceive().TryInsertAsync(Arg.Any<Invoice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_RejectsNonStringOptionalFieldsInsteadOfSilentlyDropping()
    {
        const string key = "incoming/2026/12/types.json";
        const string json = """
            [
              {"invoiceId":"INV-TYPE-1","customerId":"C1","customerName":"Alpha","amount":10.00,"currency":123,"issuedAt":"2026-12-20"},
              {"invoiceId":"INV-TYPE-2","customerId":"C1","customerName":"Alpha","amount":10.00,"currency":"BRL","taxId":999,"issuedAt":"2026-12-20"}
            ]
            """;

        _storage.DownloadWithMetadataAsync("my-bucket", key, Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new DownloadedBatchObject(json, new Dictionary<string, string>()));

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", key, "JOB-TYPES");

        Assert.Equal(2, result.FailedCount);
        Assert.Equal(0, result.SucceededCount);
    }

    [Fact]
    public async Task ExecuteAsync_AlreadyTerminalJob_SkipsDuplicateSqsDeliveryIdempotently()
    {
        BatchJob completedJob = BatchJob.Start("my-bucket", "incoming/done.json", "JOB-DONE");
        completedJob.SetFileMetadata("abc", 1);
        completedJob.RecordSucceeded();
        completedJob.Complete();

        _jobRepo.GetByIdAsync("JOB-DONE", Arg.Any<CancellationToken>()).Returns(completedJob);

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", "incoming/done.json", "JOB-DONE");

        Assert.Equal("Completed", result.Status);
        Assert.Equal(1, result.SucceededCount);
        await _storage.DidNotReceive().DownloadWithMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_UntrustedBucketOrPath_FailsJobAndSendsToDlqWithoutDownloading()
    {
        BatchJobDto result = await _sut.ExecuteAsync("attacker-bucket", "incoming/evil.json", "JOB-EVIL");

        Assert.Equal("Failed", result.Status);
        await _storage.DidNotReceive().DownloadWithMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _queue.Received(1).SendToDeadLetterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_MissingS3Object_MarksJobFailedWithoutRetrying()
    {
        _storage.DownloadWithMetadataAsync("my-bucket", "incoming/missing.json", Arg.Any<long>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BatchObjectNotFoundException("my-bucket", "incoming/missing.json"));

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", "incoming/missing.json", "JOB-MISSING");

        Assert.Equal("Failed", result.Status);
        await _queue.Received(1).SendToDeadLetterAsync(
            Arg.Is<string>(s => s.Contains("BATCH_FILE_FAILURE", StringComparison.Ordinal)),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_MalformedJsonFile_MarksJobFailedAndSendsToDlq()
    {
        _storage.DownloadWithMetadataAsync("my-bucket", "incoming/broken.json", Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new DownloadedBatchObject("{ not valid json", new Dictionary<string, string>()));

        BatchJobDto result = await _sut.ExecuteAsync("my-bucket", "incoming/broken.json", "JOB-BROKEN");

        Assert.Equal(BatchJobStatus.Failed.ToString(), result.Status);
        Assert.NotNull(result.FailureReason);
        await _queue.Received(1).SendToDeadLetterAsync(
            Arg.Is<string>(s => s.Contains("BATCH_FILE_FAILURE", StringComparison.Ordinal)),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }
}
