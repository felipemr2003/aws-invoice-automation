using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Infrastructure.Messaging;
using InvoiceAutomation.Worker;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace InvoiceAutomation.UnitTests;

public sealed class InvoiceBatchFunctionTests
{
    [Fact]
    public void ParseTargets_WithMultipleS3Records_DecodesUrlEncodedKeysAndParsesEveryRecord()
    {
        const string s3NotificationBody = """
            {
              "Records": [
                { "s3": { "bucket": { "name": "raw-bucket" }, "object": { "key": "incoming/2026/12/29/JOB-0123456789abcdef-file+1.json" } } },
                { "s3": { "bucket": { "name": "raw-bucket" }, "object": { "key": "incoming/file%202.json" } } }
              ]
            }
            """;

        List<BatchIngestionMessage> targets = InvoiceBatchFunction.ParseTargets(s3NotificationBody, "corr-1", out bool isTestEvent);

        Assert.False(isTestEvent);
        Assert.Equal(2, targets.Count);
        Assert.Equal("JOB-0123456789abcdef", targets[0].JobId);
        Assert.Equal("incoming/2026/12/29/JOB-0123456789abcdef-file 1.json", targets[0].ObjectKey);
        Assert.Equal(string.Empty, targets[1].JobId);
        Assert.Equal("incoming/file 2.json", targets[1].ObjectKey);
    }

    [Fact]
    public void ParseTargets_WithDirectMessage_PreservesLiteralPlusInKey()
    {
        const string directBody = """{"jobId":"J1","bucketName":"raw-bucket","objectKey":"incoming/2026+00.json","correlationId":"c1"}""";

        List<BatchIngestionMessage> targets = InvoiceBatchFunction.ParseTargets(directBody, "fallback", out bool isTestEvent);

        Assert.False(isTestEvent);
        Assert.Single(targets);
        Assert.Equal("incoming/2026+00.json", targets[0].ObjectKey);
    }

    [Fact]
    public void ParseTargets_WithS3TestEvent_FlagsAsTestEventWithoutError()
    {
        const string testEvent = """{"Service":"Amazon S3","Event":"s3:TestEvent","Bucket":"raw-bucket"}""";

        List<BatchIngestionMessage> targets = InvoiceBatchFunction.ParseTargets(testEvent, "corr-1", out bool isTestEvent);

        Assert.True(isTestEvent);
        Assert.Empty(targets);
    }

    [Theory]
    [InlineData("""{"type":"BATCH_ITEM_FAILURE","jobId":"J1","bucketName":"b","objectKey":"incoming/a.json"}""", false)]
    [InlineData("""{"type":"BATCH_FILE_FAILURE","jobId":"J1","bucketName":"b","objectKey":"incoming/a.json"}""", false)]
    [InlineData("""{"jobId":"J1","bucketName":"b","objectKey":"incoming/a.json","correlationId":"c1"}""", true)]
    [InlineData("""{"Records":[{"s3":{"bucket":{"name":"b"},"object":{"key":"incoming/a.json"}}}]}""", true)]
    public void TryBuildRedrivePayload_RejectsQuarantineDiagnosticEnvelopes(string body, bool expectedRedrivable)
    {
        bool actual = SqsMessageQueue.TryBuildRedrivePayload(body, out _);

        Assert.Equal(expectedRedrivable, actual);
    }

    [Fact]
    public async Task FunctionHandlerAsync_TwoParameterLambdaEntrypoint_ReportsPartialBatchItemFailure()
    {
        IObjectStorage storage = Substitute.For<IObjectStorage>();
        IInvoiceRepository invoiceRepo = Substitute.For<IInvoiceRepository>();
        IBatchJobRepository jobRepo = Substitute.For<IBatchJobRepository>();
        IMessageQueue queue = Substitute.For<IMessageQueue>();

        storage.DownloadWithMetadataAsync("bucket", "incoming/ok.json", Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new DownloadedBatchObject("[]", new Dictionary<string, string>()));
        storage.DownloadWithMetadataAsync("bucket", "incoming/transient.json", Arg.Any<long>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Simulated S3 outage"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton(invoiceRepo);
        services.AddSingleton(jobRepo);
        services.AddSingleton(queue);
        services.AddSingleton(new PipelineSettings { BucketName = "bucket" });
        services.AddScoped<ProcessBatchFileUseCase>();

        using ServiceProvider sp = services.BuildServiceProvider();
        using var function = new InvoiceBatchFunction(sp);

        ILambdaContext lambdaContext = Substitute.For<ILambdaContext>();
        lambdaContext.AwsRequestId.Returns("req-123");
        lambdaContext.RemainingTime.Returns(TimeSpan.FromSeconds(30));

        var sqsEvent = new SQSEvent
        {
            Records =
            [
                new SQSEvent.SQSMessage { MessageId = "msg-ok", Body = """{"jobId":"J1","bucketName":"bucket","objectKey":"incoming/ok.json","correlationId":"c1"}""" },
                new SQSEvent.SQSMessage { MessageId = "msg-fail", Body = """{"jobId":"J2","bucketName":"bucket","objectKey":"incoming/transient.json","correlationId":"c2"}""" }
            ]
        };

        SQSBatchResponse response = await function.FunctionHandlerAsync(sqsEvent, lambdaContext);

        Assert.Single(response.BatchItemFailures);
        Assert.Equal("msg-fail", response.BatchItemFailures[0].ItemIdentifier);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenCancelledMidBatch_ReportsRemainingRecordsAsFailures()
    {
        IObjectStorage storage = Substitute.For<IObjectStorage>();
        IInvoiceRepository invoiceRepo = Substitute.For<IInvoiceRepository>();
        IBatchJobRepository jobRepo = Substitute.For<IBatchJobRepository>();
        IMessageQueue queue = Substitute.For<IMessageQueue>();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton(invoiceRepo);
        services.AddSingleton(jobRepo);
        services.AddSingleton(queue);
        services.AddSingleton(new PipelineSettings { BucketName = "bucket" });
        services.AddScoped<ProcessBatchFileUseCase>();

        using ServiceProvider sp = services.BuildServiceProvider();
        using var function = new InvoiceBatchFunction(sp);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sqsEvent = new SQSEvent
        {
            Records =
            [
                new SQSEvent.SQSMessage { MessageId = "msg-1", Body = "{}" },
                new SQSEvent.SQSMessage { MessageId = "msg-2", Body = "{}" }
            ]
        };

        SQSBatchResponse response = await function.ProcessBatchAsync(sqsEvent, cancellationToken: cts.Token);

        Assert.Equal(2, response.BatchItemFailures.Count);
        Assert.Equal("msg-1", response.BatchItemFailures[0].ItemIdentifier);
        Assert.Equal("msg-2", response.BatchItemFailures[1].ItemIdentifier);
    }
}
