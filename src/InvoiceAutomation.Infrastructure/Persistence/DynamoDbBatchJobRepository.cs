using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure.Persistence;

public sealed class DynamoDbBatchJobRepository(
    IAmazonDynamoDB dynamoDb,
    IOptions<AwsPipelineOptions> options) : IBatchJobRepository
{
    public const string RecentCreatedIndex = "recent-created-index";
    public const string BatchJobEntityType = "BATCH_JOB";

    private readonly AwsPipelineOptions _options = options.Value;

    public async Task SaveAsync(BatchJob job, CancellationToken cancellationToken = default)
    {
        var item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["job_id"] = new() { S = job.JobId },
            ["entity_type"] = new() { S = BatchJobEntityType },
            ["bucket_name"] = new() { S = job.BucketName },
            ["object_key"] = new() { S = job.ObjectKey },
            ["file_sha256"] = new() { S = job.FileSha256 },
            ["status"] = new() { S = job.Status.ToString() },
            ["total_items"] = new() { N = job.TotalItems.ToString(CultureInfo.InvariantCulture) },
            ["succeeded_count"] = new() { N = job.SucceededCount.ToString(CultureInfo.InvariantCulture) },
            ["duplicate_count"] = new() { N = job.DuplicateCount.ToString(CultureInfo.InvariantCulture) },
            ["failed_count"] = new() { N = job.FailedCount.ToString(CultureInfo.InvariantCulture) },
            ["errors_truncated"] = new() { BOOL = job.ErrorsTruncated },
            ["errors_json"] = new() { S = JsonSerializer.Serialize(job.Errors) },
            ["created_at_utc"] = new() { S = job.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture) }
        };

        if (job.CompletedAtUtc.HasValue)
        {
            item["completed_at_utc"] = new() { S = job.CompletedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) };
        }

        if (!string.IsNullOrWhiteSpace(job.FailureReason))
        {
            item["failure_reason"] = new() { S = job.FailureReason };
        }

        if (job.ExpiresAtUnixSeconds.HasValue)
        {
            item["expires_at"] = new() { N = job.ExpiresAtUnixSeconds.Value.ToString(CultureInfo.InvariantCulture) };
        }

        await dynamoDb.PutItemAsync(
            new PutItemRequest
            {
                TableName = _options.BatchJobsTableName,
                Item = item
            },
            cancellationToken);
    }

    public async Task<BatchJob?> GetByIdAsync(string jobId, CancellationToken cancellationToken = default)
    {
        GetItemResponse response = await dynamoDb.GetItemAsync(
            new GetItemRequest
            {
                TableName = _options.BatchJobsTableName,
                Key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    ["job_id"] = new() { S = jobId }
                }
            },
            cancellationToken);

        return response.IsItemSet && response.Item.Count > 0 ? FromItem(response.Item) : null;
    }

    public async Task<PagedResult<BatchJob>> ListRecentAsync(
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default)
    {
        const string scope = "jobs:recent";
        QueryResponse response = await dynamoDb.QueryAsync(
            new QueryRequest
            {
                TableName = _options.BatchJobsTableName,
                IndexName = RecentCreatedIndex,
                KeyConditionExpression = "entity_type = :entityType",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":entityType"] = new() { S = BatchJobEntityType }
                },
                ScanIndexForward = false,
                Limit = limit,
                ExclusiveStartKey = DynamoDbCursorCodec.Decode(nextToken, scope, _options.CursorSigningKey)
            },
            cancellationToken);

        return new PagedResult<BatchJob>(
            [.. response.Items.Select(FromItem)],
            DynamoDbCursorCodec.Encode(response.LastEvaluatedKey, scope, _options.CursorSigningKey));
    }

    private static BatchJob FromItem(Dictionary<string, AttributeValue> item)
    {
        string errorsJson = item.TryGetValue("errors_json", out AttributeValue? errVal) ? errVal.S : "[]";
        List<BatchItemError> errors = JsonSerializer.Deserialize<List<BatchItemError>>(errorsJson) ?? [];
        bool errorsTruncated = item.TryGetValue("errors_truncated", out AttributeValue? truncVal) && truncVal.IsBOOLSet && truncVal.BOOL;

        DateTimeOffset? completedAtUtc = item.TryGetValue("completed_at_utc", out AttributeValue? compVal)
            ? DateTimeOffset.Parse(compVal.S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
        string? failureReason = item.TryGetValue("failure_reason", out AttributeValue? reasonVal)
            ? reasonVal.S
            : null;
        long? expiresAt = item.TryGetValue("expires_at", out AttributeValue? expVal) && long.TryParse(expVal.N, CultureInfo.InvariantCulture, out long parsedExp)
            ? parsedExp
            : null;

        return BatchJob.Rehydrate(
            item["job_id"].S,
            item["bucket_name"].S,
            item["object_key"].S,
            item.TryGetValue("file_sha256", out AttributeValue? shaVal) ? shaVal.S : string.Empty,
            Enum.Parse<BatchJobStatus>(item["status"].S, ignoreCase: true),
            int.Parse(item["total_items"].N, CultureInfo.InvariantCulture),
            int.Parse(item["succeeded_count"].N, CultureInfo.InvariantCulture),
            int.Parse(item["duplicate_count"].N, CultureInfo.InvariantCulture),
            int.Parse(item["failed_count"].N, CultureInfo.InvariantCulture),
            errorsTruncated,
            errors,
            DateTimeOffset.Parse(item["created_at_utc"].S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            completedAtUtc,
            failureReason,
            expiresAt);
    }
}
