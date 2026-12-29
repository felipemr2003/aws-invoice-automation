using Amazon.DynamoDBv2.Model;
using InvoiceAutomation.Domain.Exceptions;
using InvoiceAutomation.Infrastructure.Persistence;
using Xunit;

namespace InvoiceAutomation.UnitTests;

public sealed class DynamoDbCursorCodecTests
{
    private const string SigningSecret = "unit-test-cursor-secret";

    [Fact]
    public void EncodeAndDecode_RoundTripsStringAndNumberAttributesWithinSameScope()
    {
        var key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity_type"] = new() { S = "INVOICE" },
            ["created_at_utc"] = new() { S = "2026-12-28T10:00:00.0000000+00:00" },
            ["seq"] = new() { N = "42" }
        };

        string? token = DynamoDbCursorCodec.Encode(key, "invoices:recent", SigningSecret);
        Assert.False(string.IsNullOrWhiteSpace(token));

        Dictionary<string, AttributeValue>? decoded = DynamoDbCursorCodec.Decode(token, "invoices:recent", SigningSecret);
        Assert.NotNull(decoded);
        Assert.Equal("INVOICE", decoded["entity_type"].S);
        Assert.Equal("42", decoded["seq"].N);
    }

    [Fact]
    public void Decode_WithDifferentQueryScope_ThrowsDomainValidationException()
    {
        var key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity_type"] = new() { S = "BATCH_JOB" }
        };

        string? token = DynamoDbCursorCodec.Encode(key, "jobs:recent", SigningSecret);
        DomainValidationException ex = Assert.Throws<DomainValidationException>(() =>
            DynamoDbCursorCodec.Decode(token, "invoices:recent", SigningSecret));

        Assert.True(ex.Errors.ContainsKey("nextToken"));
    }

    [Fact]
    public void Decode_WithTamperedSignature_ThrowsDomainValidationException()
    {
        var key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity_type"] = new() { S = "INVOICE" }
        };

        string? token = DynamoDbCursorCodec.Encode(key, "invoices:recent", SigningSecret);
        string tampered = token![..^2] + "AA";

        Assert.Throws<DomainValidationException>(() =>
            DynamoDbCursorCodec.Decode(tampered, "invoices:recent", SigningSecret));
    }

    [Theory]
    [InlineData("!!!not-base64!!!")]
    [InlineData("e30")]
    [InlineData("abc.def.ghi")]
    public void Decode_WithMalformedOrUnsignedCursor_ThrowsDomainValidationException(string badToken)
    {
        DomainValidationException ex = Assert.Throws<DomainValidationException>(() =>
            DynamoDbCursorCodec.Decode(badToken, "invoices:recent", SigningSecret));
        Assert.True(ex.Errors.ContainsKey("nextToken"));
    }

    [Fact]
    public void Decode_WithOversizedCursor_ThrowsDomainValidationException()
    {
        string oversized = new('a', 3000);
        Assert.Throws<DomainValidationException>(() =>
            DynamoDbCursorCodec.Decode(oversized, "invoices:recent", SigningSecret));
    }
}
