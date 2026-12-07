using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace NoMore2PmRush.Services;

public sealed record SsoIdentity(string ObjectId, string DisplayName, string Email, bool IsAdmin);

/// <summary>
/// Implements Microsoft Entra ID (Azure AD) OpenID Connect Authorization Code flow
/// with official JWKS id_token validation. Works alongside LocalDemo mode via appsettings.json.
/// </summary>
public sealed class MicrosoftSsoService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private ConfigurationManager<OpenIdConnectConfiguration>? _oidcConfigManager;

    public MicrosoftSsoService(IConfiguration config, IHttpClientFactory httpClientFactory)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
    }

    public string AuthMode => _config["Auth:Mode"] ?? "LocalDemo";
    public bool IsMicrosoftSsoConfigured =>
        string.Equals(AuthMode, "MicrosoftSso", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(_config["Auth:Microsoft:TenantId"]) &&
        !string.IsNullOrWhiteSpace(_config["Auth:Microsoft:ClientId"]) &&
        !string.IsNullOrWhiteSpace(_config["Auth:Microsoft:ClientSecret"]);

    public string BuildAuthorizeUrl(string redirectUri, string state, string nonce)
    {
        var tenantId = _config["Auth:Microsoft:TenantId"] ?? throw new InvalidOperationException("Microsoft TenantId missing.");
        var clientId = _config["Auth:Microsoft:ClientId"] ?? throw new InvalidOperationException("Microsoft ClientId missing.");

        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["response_mode"] = "query",
            ["scope"] = "openid profile email",
            ["state"] = state,
            ["nonce"] = nonce
        };

        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/authorize?{qs}";
    }

    public async Task<SsoIdentity> ExchangeCodeAndValidateAsync(
        string code,
        string redirectUri,
        string expectedNonce,
        CancellationToken ct = default)
    {
        var tenantId = _config["Auth:Microsoft:TenantId"] ?? throw new InvalidOperationException("Microsoft TenantId missing.");
        var clientId = _config["Auth:Microsoft:ClientId"] ?? throw new InvalidOperationException("Microsoft ClientId missing.");
        var clientSecret = _config["Auth:Microsoft:ClientSecret"] ?? throw new InvalidOperationException("Microsoft ClientSecret missing.");

        // 1. Exchange authorization code for id_token at Microsoft token endpoint
        var tokenUrl = $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";
        var http = _httpClientFactory.CreateClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["scope"] = "openid profile email"
        });

        using var resp = await http.PostAsync(tokenUrl, form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Microsoft token exchange failed ({(int)resp.StatusCode}).");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("id_token", out var idTokenEl))
        {
            throw new InvalidOperationException("Microsoft response did not contain an id_token.");
        }

        var idToken = idTokenEl.GetString()!;

        // 2. Validate id_token signature, issuer, audience, and nonce against Microsoft JWKS
        var metadataAddress = $"https://login.microsoftonline.com/{tenantId}/v2.0/.well-known/openid-configuration";
        _oidcConfigManager ??= new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataAddress,
            new OpenIdConnectConfigurationRetriever());

        var oidcConfig = await _oidcConfigManager.GetConfigurationAsync(ct);

        var validationParams = new TokenValidationParameters
        {
            ValidIssuer = oidcConfig.Issuer,
            ValidAudience = clientId,
            IssuerSigningKeys = oidcConfig.SigningKeys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true
        };

        var handler = new JsonWebTokenHandler();
        var result = await handler.ValidateTokenAsync(idToken, validationParams);
        if (!result.IsValid)
        {
            throw new SecurityTokenException($"Invalid Microsoft id_token: {result.Exception?.Message}");
        }

        var tokenNonce = result.Claims.TryGetValue("nonce", out var n) ? n?.ToString() : null;
        if (!string.Equals(tokenNonce, expectedNonce, StringComparison.Ordinal))
        {
            throw new SecurityTokenException("OIDC nonce mismatch.");
        }

        var oid = result.Claims.TryGetValue("oid", out var o) ? o?.ToString() : null;
        var email = result.Claims.TryGetValue("preferred_username", out var u) ? u?.ToString()
                  : result.Claims.TryGetValue("email", out var e) ? e?.ToString() : null;
        var name = result.Claims.TryGetValue("name", out var nm) ? nm?.ToString() : email;

        if (string.IsNullOrWhiteSpace(oid) || string.IsNullOrWhiteSpace(email))
        {
            throw new SecurityTokenException("Missing required oid or email claims.");
        }

        var adminEmails = _config.GetSection("Auth:Microsoft:AdminEmails").Get<string[]>() ?? [];
        var isAdmin = adminEmails.Any(a => a.Equals(email, StringComparison.OrdinalIgnoreCase));

        return new SsoIdentity(oid, name ?? email, email, isAdmin);
    }
}
