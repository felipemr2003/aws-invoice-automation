using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure.Persistence;

public sealed class DynamoDbInvoiceRepository(
    IAmazonDynamoDB dynamoDb,
    IOptions<AwsPipelineOptions> options) : IInvoiceRepository
{
    public const string CustomerIssuedIndex = "customer-issued-index";
    public const string StatusIssuedIndex = "status-issued-index";
    public const string RecentCreatedIndex = "recent-created-index";
    public const string InvoiceEntityType = "INVOICE";

    private readonly AwsPipelineOptions _options = options.Value;

    public async Task<bool> TryInsertAsync(Invoice invoice, CancellationToken cancellationToken = default)
    {
        var request = new PutItemRequest
        {
            TableName = _options.InvoicesTableName,
            Item = ToItem(invoice),
            ConditionExpression = "attribute_not_exists(invoice_id)"
        };

        try
        {
            await dynamoDb.PutItemAsync(request, cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task<AtomicInsertOutcome> TryInsertWithIdempotencyAsync(
        Invoice invoice,
        IdempotencyRecord idempotencyRecord,
        CancellationToken cancellationToken = default)
    {
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var idempotencyItem = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["idempotency_key"] = new() { S = idempotencyRecord.IdempotencyKey },
            ["request_hash"] = new() { S = idempotencyRecord.RequestHash },
            ["invoice_id"] = new() { S = idempotencyRecord.InvoiceId },
            ["created_at_utc"] = new() { S = idempotencyRecord.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture) },
            ["expires_at"] = new() { N = idempotencyRecord.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture) }
        };

        var request = new TransactWriteItemsRequest
        {
            TransactItems =
            [
                new TransactWriteItem
                {
                    Put = new Put
                    {
                        TableName = _options.InvoicesTableName,
                        Item = ToItem(invoice),
                        ConditionExpression = "attribute_not_exists(invoice_id)"
                    }
                },
                new TransactWriteItem
                {
                    Put = new Put
                    {
                        TableName = _options.IdempotencyTableName,
                        Item = idempotencyItem,
                        ConditionExpression = "attribute_not_exists(idempotency_key) OR expires_at <= :now",
                        ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                        {
                            [":now"] = new() { N = nowUnix.ToString(CultureInfo.InvariantCulture) }
                        }
                    }
                }
            ]
        };

        try
        {
            await dynamoDb.TransactWriteItemsAsync(request, cancellationToken);
            return AtomicInsertOutcome.Inserted;
        }
        catch (TransactionCanceledException ex)
        {
            bool idempotencyFailed = ex.CancellationReasons is { Count: >= 2 }
                && string.Equals(ex.CancellationReasons[1].Code, "ConditionalCheckFailed", StringComparison.Ordinal);

            if (idempotencyFailed)
            {
                return AtomicInsertOutcome.IdempotencyKeyExists;
            }

            return AtomicInsertOutcome.DuplicateInvoice;
        }
    }

    public async Task<Invoice?> GetByIdAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        GetItemResponse response = await dynamoDb.GetItemAsync(
            new GetItemRequest
            {
                TableName = _options.InvoicesTableName,
                Key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    ["invoice_id"] = new() { S = invoiceId }
                }
            },
            cancellationToken);

        return response.IsItemSet && response.Item.Count > 0 ? FromItem(response.Item) : null;
    }

    public async Task<PagedResult<Invoice>> QueryByCustomerAsync(
        string customerId,
        InvoiceStatus? status = null,
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default)
    {
        string scope = $"invoices:customer:{customerId}:{status?.ToString() ?? "*"}";
        var results = new List<Invoice>(Math.Min(limit, 50));
        Dictionary<string, AttributeValue>? exclusiveStartKey = DynamoDbCursorCodec.Decode(nextToken, scope, _options.CursorSigningKey);
        int pagesRead = 0;
        int maxPages = status.HasValue ? 3 : 1;
        Dictionary<string, AttributeValue>? lastEvaluatedKey = null;

        while (results.Count < limit && pagesRead < maxPages)
        {
            pagesRead++;
            var request = new QueryRequest
            {
                TableName = _options.InvoicesTableName,
                IndexName = CustomerIssuedIndex,
                KeyConditionExpression = "customer_id = :customerId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":customerId"] = new() { S = customerId }
                },
                ScanIndexForward = false,
                Limit = status.HasValue ? Math.Min(200, Math.Max(limit, 50)) : limit,
                ExclusiveStartKey = exclusiveStartKey
            };

            if (status.HasValue)
            {
                request.FilterExpression = "#st = :status";
                request.ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["#st"] = "status"
                };
                request.ExpressionAttributeValues[":status"] = new() { S = status.Value.ToString() };
            }

            QueryResponse response = await dynamoDb.QueryAsync(request, cancellationToken);
            foreach (Dictionary<string, AttributeValue> item in response.Items)
            {
                results.Add(FromItem(item));
                if (results.Count >= limit)
                {
                    break;
                }
            }

            lastEvaluatedKey = response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null;
            if (lastEvaluatedKey is null)
            {
                break;
            }

            exclusiveStartKey = lastEvaluatedKey;
        }

        return new PagedResult<Invoice>(results, DynamoDbCursorCodec.Encode(lastEvaluatedKey, scope, _options.CursorSigningKey));
    }

    public async Task<PagedResult<Invoice>> QueryByStatusAsync(
        InvoiceStatus status,
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default)
    {
        string scope = $"invoices:status:{status}";
        QueryResponse response = await dynamoDb.QueryAsync(
            new QueryRequest
            {
                TableName = _options.InvoicesTableName,
                IndexName = StatusIssuedIndex,
                KeyConditionExpression = "#st = :status",
                ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["#st"] = "status"
                },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":status"] = new() { S = status.ToString() }
                },
                ScanIndexForward = false,
                Limit = limit,
                ExclusiveStartKey = DynamoDbCursorCodec.Decode(nextToken, scope, _options.CursorSigningKey)
            },
            cancellationToken);

        return new PagedResult<Invoice>(
            [.. response.Items.Select(FromItem)],
            DynamoDbCursorCodec.Encode(response.LastEvaluatedKey, scope, _options.CursorSigningKey));
    }

    public async Task<PagedResult<Invoice>> ListRecentAsync(
        int limit = 50,
        string? nextToken = null,
        CancellationToken cancellationToken = default)
    {
        const string scope = "invoices:recent";
        QueryResponse response = await dynamoDb.QueryAsync(
            new QueryRequest
            {
                TableName = _options.InvoicesTableName,
                IndexName = RecentCreatedIndex,
                KeyConditionExpression = "entity_type = :entityType",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":entityType"] = new() { S = InvoiceEntityType }
                },
                ScanIndexForward = false,
                Limit = limit,
                ExclusiveStartKey = DynamoDbCursorCodec.Decode(nextToken, scope, _options.CursorSigningKey)
            },
            cancellationToken);

        return new PagedResult<Invoice>(
            [.. response.Items.Select(FromItem)],
            DynamoDbCursorCodec.Encode(response.LastEvaluatedKey, scope, _options.CursorSigningKey));
    }

    private static Dictionary<string, AttributeValue> ToItem(Invoice invoice)
    {
        var item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["invoice_id"] = new() { S = invoice.InvoiceId },
            ["entity_type"] = new() { S = InvoiceEntityType },
            ["customer_id"] = new() { S = invoice.CustomerId },
            ["customer_name"] = new() { S = invoice.CustomerName },
            ["amount"] = new() { N = invoice.Amount.ToString("F2", CultureInfo.InvariantCulture) },
            ["currency"] = new() { S = invoice.Currency },
            ["issued_at"] = new() { S = invoice.IssuedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            ["status"] = new() { S = invoice.Status.ToString() },
            ["created_at_utc"] = new() { S = invoice.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture) }
        };

        if (!string.IsNullOrWhiteSpace(invoice.TaxId))
        {
            item["tax_id"] = new() { S = invoice.TaxId };
        }

        if (!string.IsNullOrWhiteSpace(invoice.SourceFile))
        {
            item["source_file"] = new() { S = invoice.SourceFile };
        }

        if (!string.IsNullOrWhiteSpace(invoice.BatchJobId))
        {
            item["batch_job_id"] = new() { S = invoice.BatchJobId };
        }

        return item;
    }

    private static Invoice FromItem(Dictionary<string, AttributeValue> item)
    {
        string invoiceId = item["invoice_id"].S;
        string customerId = item["customer_id"].S;
        string customerName = item["customer_name"].S;
        decimal amount = decimal.Parse(item["amount"].N, CultureInfo.InvariantCulture);
        string currency = item["currency"].S;
        DateOnly issuedAt = DateOnly.ParseExact(item["issued_at"].S, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        InvoiceStatus status = Enum.Parse<InvoiceStatus>(item["status"].S, ignoreCase: true);
        DateTimeOffset createdAtUtc = DateTimeOffset.Parse(item["created_at_utc"].S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        string? taxId = item.TryGetValue("tax_id", out AttributeValue? taxVal) ? taxVal.S : null;
        string? sourceFile = item.TryGetValue("source_file", out AttributeValue? srcVal) ? srcVal.S : null;
        string? batchJobId = item.TryGetValue("batch_job_id", out AttributeValue? jobVal) ? jobVal.S : null;

        return Invoice.Rehydrate(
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
}
