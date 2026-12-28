using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure.Persistence;

public sealed class DynamoDbIdempotencyStore(
    IAmazonDynamoDB dynamoDb,
    IOptions<AwsPipelineOptions> options) : IIdempotencyStore
{
    private readonly AwsPipelineOptions _options = options.Value;

    public async Task<IdempotencyRecord?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        GetItemResponse response = await dynamoDb.GetItemAsync(
            new GetItemRequest
            {
                TableName = _options.IdempotencyTableName,
                Key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    ["idempotency_key"] = new() { S = idempotencyKey }
                }
            },
            cancellationToken);

        if (!response.IsItemSet || response.Item.Count == 0)
        {
            return null;
        }

        Dictionary<string, AttributeValue> item = response.Item;
        long expiresAt = long.Parse(item["expires_at"].N, CultureInfo.InvariantCulture);
        if (expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            return null;
        }

        return new IdempotencyRecord(
            item["idempotency_key"].S,
            item["request_hash"].S,
            item["invoice_id"].S,
            DateTimeOffset.Parse(item["created_at_utc"].S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            expiresAt);
    }

    public async Task SaveAsync(IdempotencyRecord record, CancellationToken cancellationToken = default)
    {
        var item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["idempotency_key"] = new() { S = record.IdempotencyKey },
            ["request_hash"] = new() { S = record.RequestHash },
            ["invoice_id"] = new() { S = record.InvoiceId },
            ["created_at_utc"] = new() { S = record.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture) },
            ["expires_at"] = new() { N = record.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture) }
        };

        await dynamoDb.PutItemAsync(
            new PutItemRequest
            {
                TableName = _options.IdempotencyTableName,
                Item = item
            },
            cancellationToken);
    }
}
