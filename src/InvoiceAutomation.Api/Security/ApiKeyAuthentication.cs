using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Api.Security;

public sealed class ApiSecurityOptions
{
    public const string SectionName = "ApiSecurity";

    public bool Enabled { get; set; } = true;
    public string HeaderName { get; set; } = "X-Api-Key";
    public string? ApiKey { get; set; }
    public string? AdminApiKey { get; set; }
}

public static class ApiAuthConstants
{
    public const string SchemeName = "ApiKey";
    public const string OperatorRole = "Operator";
    public const string AdminRole = "Admin";
    public const string OperatorPolicy = "OperatorOnly";
    public const string AdminPolicy = "AdminOnly";
}

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    IOptionsMonitor<ApiSecurityOptions> securityOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        ApiSecurityOptions security = securityOptions.CurrentValue;

        if (!security.Enabled)
        {
            Claim[] devClaims =
            [
                new(ClaimTypes.Name, "local-dev"),
                new(ClaimTypes.Role, ApiAuthConstants.OperatorRole),
                new(ClaimTypes.Role, ApiAuthConstants.AdminRole)
            ];
            var devIdentity = new ClaimsIdentity(devClaims, ApiAuthConstants.SchemeName);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(devIdentity), ApiAuthConstants.SchemeName)));
        }

        string headerName = string.IsNullOrWhiteSpace(security.HeaderName) ? "X-Api-Key" : security.HeaderName;
        if (!Request.Headers.TryGetValue(headerName, out Microsoft.Extensions.Primitives.StringValues providedValues))
        {
            return Task.FromResult(AuthenticateResult.Fail("Missing API key header."));
        }

        string providedKey = providedValues.ToString().Trim();
        if (string.IsNullOrEmpty(providedKey))
        {
            return Task.FromResult(AuthenticateResult.Fail("Empty API key header."));
        }

        bool isAdmin = !string.IsNullOrWhiteSpace(security.AdminApiKey)
            && ConstantTimeMatches(providedKey, security.AdminApiKey);
        bool isOperator = !string.IsNullOrWhiteSpace(security.ApiKey)
            && ConstantTimeMatches(providedKey, security.ApiKey);

        if (!isAdmin && !isOperator)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, isAdmin ? "api-admin" : "api-operator"),
            new(ClaimTypes.Role, ApiAuthConstants.OperatorRole)
        };

        if (isAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, ApiAuthConstants.AdminRole));
        }

        var identity = new ClaimsIdentity(claims, ApiAuthConstants.SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), ApiAuthConstants.SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        IResult result = Results.Problem(
            title: "Unauthorized",
            detail: "A valid API key is required to access this resource.",
            statusCode: StatusCodes.Status401Unauthorized);
        await result.ExecuteAsync(Context);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        IResult result = Results.Problem(
            title: "Forbidden",
            detail: "Your API key does not have sufficient privileges for this operation.",
            statusCode: StatusCodes.Status403Forbidden);
        await result.ExecuteAsync(Context);
    }

    private static bool ConstantTimeMatches(string provided, string expected)
    {
        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }
}
