using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using InvoiceAutomation.Domain.Exceptions;

namespace InvoiceAutomation.Infrastructure.Persistence;

public static class DynamoDbCursorCodec
{
    private const int MaxTokenLength = 2048;
    private static readonly byte[] FallbackSigningKey = RandomNumberGenerator.GetBytes(32);

    public static string? Encode(
        Dictionary<string, AttributeValue>? lastEvaluatedKey,
        string scope,
        string? signingSecret = null)
    {
        if (lastEvaluatedKey is null || lastEvaluatedKey.Count == 0)
        {
            return null;
        }

        var attributes = new Dictionary<string, CursorAttribute>(StringComparer.Ordinal);
        foreach ((string key, AttributeValue value) in lastEvaluatedKey)
        {
            if (!string.IsNullOrEmpty(value.S))
            {
                attributes[key] = new CursorAttribute("S", value.S);
            }
            else if (!string.IsNullOrEmpty(value.N))
            {
                attributes[key] = new CursorAttribute("N", value.N);
            }
        }

        if (attributes.Count == 0)
        {
            return null;
        }

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new CursorPayload(scope, attributes));
        byte[] mac = ComputeMac(payloadBytes, signingSecret);

        return $"{ToBase64Url(payloadBytes)}.{ToBase64Url(mac)}";
    }

    public static Dictionary<string, AttributeValue>? Decode(
        string? nextToken,
        string expectedScope,
        string? signingSecret = null)
    {
        if (string.IsNullOrWhiteSpace(nextToken))
        {
            return null;
        }

        string trimmed = nextToken.Trim();
        if (trimmed.Length > MaxTokenLength)
        {
            throw new DomainValidationException("nextToken", "Pagination cursor exceeds maximum allowed length.");
        }

        int dotIndex = trimmed.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex <= 0 || dotIndex >= trimmed.Length - 1 || trimmed.IndexOf('.', dotIndex + 1) >= 0)
        {
            throw new DomainValidationException("nextToken", "Pagination cursor is malformed.");
        }

        try
        {
            byte[] payloadBytes = FromBase64Url(trimmed[..dotIndex]);
            byte[] providedMac = FromBase64Url(trimmed[(dotIndex + 1)..]);
            byte[] expectedMac = ComputeMac(payloadBytes, signingSecret);

            if (!CryptographicOperations.FixedTimeEquals(providedMac, expectedMac))
            {
                throw new DomainValidationException("nextToken", "Pagination cursor signature is invalid.");
            }

            CursorPayload? parsed = JsonSerializer.Deserialize<CursorPayload>(payloadBytes);
            if (parsed is null || !string.Equals(parsed.Scope, expectedScope, StringComparison.Ordinal))
            {
                throw new DomainValidationException("nextToken", "Pagination cursor does not match this query.");
            }

            if (parsed.Attributes is null || parsed.Attributes.Count == 0 || parsed.Attributes.Count > 10)
            {
                throw new DomainValidationException("nextToken", "Pagination cursor is invalid.");
            }

            var result = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
            foreach ((string key, CursorAttribute attr) in parsed.Attributes)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrEmpty(attr.Value))
                {
                    throw new DomainValidationException("nextToken", "Pagination cursor contains an empty attribute.");
                }

                result[key] = attr.Type switch
                {
                    "S" => new AttributeValue { S = attr.Value },
                    "N" when decimal.TryParse(attr.Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                        => new AttributeValue { N = attr.Value },
                    _ => throw new DomainValidationException("nextToken", "Pagination cursor contains an invalid attribute value.")
                };
            }

            return result;
        }
        catch (DomainValidationException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new DomainValidationException("nextToken", "Pagination cursor is malformed.");
        }
    }

    private static byte[] ComputeMac(byte[] payloadBytes, string? signingSecret)
    {
        byte[] key = string.IsNullOrWhiteSpace(signingSecret)
            ? FallbackSigningKey
            : SHA256.HashData(Encoding.UTF8.GetBytes(signingSecret));
        return HMACSHA256.HashData(key, payloadBytes);
    }

    private static string ToBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static byte[] FromBase64Url(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod == 2)
        {
            padded += "==";
        }
        else if (mod == 3)
        {
            padded += "=";
        }
        else if (mod == 1)
        {
            throw new FormatException("Invalid Base64Url length.");
        }

        return Convert.FromBase64String(padded);
    }

    private sealed record CursorPayload(string Scope, Dictionary<string, CursorAttribute> Attributes);
    private sealed record CursorAttribute(string Type, string Value);
}
