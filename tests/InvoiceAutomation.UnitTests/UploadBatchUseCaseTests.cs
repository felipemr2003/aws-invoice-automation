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

public sealed class UploadBatchUseCaseTests
{
    private readonly IObjectStorage _storage = Substitute.For<IObjectStorage>();
    private readonly IBatchJobRepository _jobRepo = Substitute.For<IBatchJobRepository>();
    private readonly IMessageQueue _queue = Substitute.For<IMessageQueue>();
    private readonly UploadBatchUseCase _sut;

    public UploadBatchUseCaseTests()
    {
        _sut = new UploadBatchUseCase(
            _storage,
            _jobRepo,
            _queue,
            new PipelineSettings { BucketName = "test-bucket", MaxBatchFileSizeBytes = 1024, MaxBatchItems = 2 },
            NullLogger<UploadBatchUseCase>.Instance);
    }

    [Fact]
    public async Task ExecuteAsync_ValidBatch_SanitizesPathTraversalAndEnqueuesMessage()
    {
        const string json = """[{"invoiceId":"INV-1"}]""";

        BatchUploadResult result = await _sut.ExecuteAsync("../../evil file!.json", json, "corr-1");

        Assert.Equal("test-bucket", result.BucketName);
        Assert.StartsWith("incoming/", result.ObjectKey, StringComparison.Ordinal);
        Assert.DoesNotContain("..", result.ObjectKey, StringComparison.Ordinal);
        Assert.EndsWith("evil_file_.json", result.ObjectKey, StringComparison.Ordinal);

        await _storage.Received(1).UploadJsonAsync("test-bucket", result.ObjectKey, json, Arg.Any<CancellationToken>());
        await _jobRepo.Received(1).SaveAsync(Arg.Is<BatchJob>(j => j.JobId == result.JobId), Arg.Any<CancellationToken>());
        await _queue.Received(1).EnqueueBatchJobAsync(
            Arg.Is<BatchIngestionMessage>(m => m.JobId == result.JobId && m.CorrelationId == "corr-1"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{not-json")]
    public async Task ExecuteAsync_InvalidContent_ThrowsDomainValidationException(string content)
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => _sut.ExecuteAsync("batch.json", content));
    }

    [Fact]
    public async Task ExecuteAsync_ExceedsMaxBatchItems_ThrowsDomainValidationException()
    {
        const string threeItems = """[{"id":1},{"id":2},{"id":3}]""";

        DomainValidationException ex = await Assert.ThrowsAsync<DomainValidationException>(() => _sut.ExecuteAsync("batch.json", threeItems));
        Assert.True(ex.Errors.ContainsKey("file"));
    }

    [Fact]
    public async Task ExecuteAsync_ExceedsMaxFileSize_ThrowsDomainValidationException()
    {
        string oversized = "[" + new string(' ', 1100) + "{}]";

        DomainValidationException ex = await Assert.ThrowsAsync<DomainValidationException>(() => _sut.ExecuteAsync("batch.json", oversized));
        Assert.True(ex.Errors.ContainsKey("file"));
    }
}
