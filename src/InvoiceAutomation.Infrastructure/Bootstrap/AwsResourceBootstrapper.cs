using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Infrastructure.Options;
using InvoiceAutomation.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure.Bootstrap;

public sealed class AwsResourceBootstrapper(
    IAmazonS3 s3Client,
    IAmazonSQS sqsClient,
    IAmazonDynamoDB dynamoDb,
    IOptions<AwsPipelineOptions> options,
    ILogger<AwsResourceBootstrapper> logger) : IAwsResourceBootstrapper
{
    private readonly AwsPipelineOptions _options = options.Value;

    public async Task EnsureResourcesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureBucketAsync(cancellationToken);
        await EnsureQueuesAsync(cancellationToken);
        await EnsureInvoicesTableAsync(cancellationToken);
        await EnsureBatchJobsTableAsync(cancellationToken);
        await EnsureIdempotencyTableAsync(cancellationToken);
    }

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        try
        {
            await s3Client.PutBucketAsync(
                new PutBucketRequest { BucketName = _options.RawInvoicesBucketName },
                cancellationToken);
            logger.LogInformation("Created S3 bucket {BucketName}.", _options.RawInvoicesBucketName);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
            logger.LogInformation("S3 bucket {BucketName} already exists.", _options.RawInvoicesBucketName);
        }
    }

    private async Task EnsureQueuesAsync(CancellationToken cancellationToken)
    {
        string dlqUrl = await EnsureQueueExistsAsync(
            _options.DeadLetterQueueName,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MessageRetentionPeriod"] = "1209600"
            },
            cancellationToken);

        GetQueueAttributesResponse dlqAttrs = await sqsClient.GetQueueAttributesAsync(
            new GetQueueAttributesRequest
            {
                QueueUrl = dlqUrl,
                AttributeNames = ["QueueArn"]
            },
            cancellationToken);

        string dlqArn = dlqAttrs.QueueARN;
        string redrivePolicy = JsonSerializer.Serialize(new
        {
            deadLetterTargetArn = dlqArn,
            maxReceiveCount = 3
        });

        await EnsureQueueExistsAsync(
            _options.IngestionQueueName,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RedrivePolicy"] = redrivePolicy,
                ["VisibilityTimeout"] = "180"
            },
            cancellationToken);

        logger.LogInformation(
            "Ensured SQS queues {IngestionQueue} and {Dlq} (maxReceiveCount=3).",
            _options.IngestionQueueName,
            _options.DeadLetterQueueName);
    }

    private async Task<string> EnsureQueueExistsAsync(
        string queueName,
        Dictionary<string, string> attributes,
        CancellationToken cancellationToken)
    {
        try
        {
            CreateQueueResponse response = await sqsClient.CreateQueueAsync(
                new CreateQueueRequest
                {
                    QueueName = queueName,
                    Attributes = attributes
                },
                cancellationToken);
            return response.QueueUrl;
        }
        catch (QueueNameExistsException)
        {
            GetQueueUrlResponse existing = await sqsClient.GetQueueUrlAsync(queueName, cancellationToken);
            await sqsClient.SetQueueAttributesAsync(existing.QueueUrl, attributes, cancellationToken);
            return existing.QueueUrl;
        }
    }

    private async Task EnsureInvoicesTableAsync(CancellationToken cancellationToken)
    {
        await CreateTableIdempotentAsync(
            new CreateTableRequest
            {
                TableName = _options.InvoicesTableName,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                AttributeDefinitions =
                [
                    new AttributeDefinition("invoice_id", ScalarAttributeType.S),
                    new AttributeDefinition("entity_type", ScalarAttributeType.S),
                    new AttributeDefinition("customer_id", ScalarAttributeType.S),
                    new AttributeDefinition("status", ScalarAttributeType.S),
                    new AttributeDefinition("issued_at", ScalarAttributeType.S),
                    new AttributeDefinition("created_at_utc", ScalarAttributeType.S)
                ],
                KeySchema =
                [
                    new KeySchemaElement("invoice_id", KeyType.HASH)
                ],
                GlobalSecondaryIndexes =
                [
                    new GlobalSecondaryIndex
                    {
                        IndexName = DynamoDbInvoiceRepository.CustomerIssuedIndex,
                        KeySchema =
                        [
                            new KeySchemaElement("customer_id", KeyType.HASH),
                            new KeySchemaElement("issued_at", KeyType.RANGE)
                        ],
                        Projection = new Projection { ProjectionType = ProjectionType.ALL }
                    },
                    new GlobalSecondaryIndex
                    {
                        IndexName = DynamoDbInvoiceRepository.StatusIssuedIndex,
                        KeySchema =
                        [
                            new KeySchemaElement("status", KeyType.HASH),
                            new KeySchemaElement("issued_at", KeyType.RANGE)
                        ],
                        Projection = new Projection { ProjectionType = ProjectionType.ALL }
                    },
                    new GlobalSecondaryIndex
                    {
                        IndexName = DynamoDbInvoiceRepository.RecentCreatedIndex,
                        KeySchema =
                        [
                            new KeySchemaElement("entity_type", KeyType.HASH),
                            new KeySchemaElement("created_at_utc", KeyType.RANGE)
                        ],
                        Projection = new Projection { ProjectionType = ProjectionType.ALL }
                    }
                ]
            },
            cancellationToken);
    }

    private async Task EnsureBatchJobsTableAsync(CancellationToken cancellationToken)
    {
        await CreateTableIdempotentAsync(
            new CreateTableRequest
            {
                TableName = _options.BatchJobsTableName,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                AttributeDefinitions =
                [
                    new AttributeDefinition("job_id", ScalarAttributeType.S),
                    new AttributeDefinition("entity_type", ScalarAttributeType.S),
                    new AttributeDefinition("created_at_utc", ScalarAttributeType.S)
                ],
                KeySchema =
                [
                    new KeySchemaElement("job_id", KeyType.HASH)
                ],
                GlobalSecondaryIndexes =
                [
                    new GlobalSecondaryIndex
                    {
                        IndexName = DynamoDbBatchJobRepository.RecentCreatedIndex,
                        KeySchema =
                        [
                            new KeySchemaElement("entity_type", KeyType.HASH),
                            new KeySchemaElement("created_at_utc", KeyType.RANGE)
                        ],
                        Projection = new Projection { ProjectionType = ProjectionType.ALL }
                    }
                ]
            },
            cancellationToken);

        await EnableTtlBestEffortAsync(_options.BatchJobsTableName, "expires_at", cancellationToken);
    }

    private async Task EnsureIdempotencyTableAsync(CancellationToken cancellationToken)
    {
        await CreateTableIdempotentAsync(
            new CreateTableRequest
            {
                TableName = _options.IdempotencyTableName,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                AttributeDefinitions =
                [
                    new AttributeDefinition("idempotency_key", ScalarAttributeType.S)
                ],
                KeySchema =
                [
                    new KeySchemaElement("idempotency_key", KeyType.HASH)
                ]
            },
            cancellationToken);

        await EnableTtlBestEffortAsync(_options.IdempotencyTableName, "expires_at", cancellationToken);
    }

    private async Task EnableTtlBestEffortAsync(string tableName, string attributeName, CancellationToken cancellationToken)
    {
        try
        {
            await dynamoDb.UpdateTimeToLiveAsync(
                new UpdateTimeToLiveRequest
                {
                    TableName = tableName,
                    TimeToLiveSpecification = new TimeToLiveSpecification
                    {
                        AttributeName = attributeName,
                        Enabled = true
                    }
                },
                cancellationToken);
        }
        catch (AmazonDynamoDBException ex)
        {
            logger.LogWarning(ex, "Could not enable TTL on {TableName}.{Attribute} (may already be enabled).", tableName, attributeName);
        }
    }

    private async Task CreateTableIdempotentAsync(CreateTableRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await dynamoDb.CreateTableAsync(request, cancellationToken);
            logger.LogInformation("Created DynamoDB table {TableName}.", request.TableName);
        }
        catch (ResourceInUseException)
        {
            logger.LogInformation("DynamoDB table {TableName} already exists.", request.TableName);
        }
    }
}
