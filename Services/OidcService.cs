using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace DbAccessManager.Services;

public sealed class OidcService(
    IHttpClientFactory httpClientFactory,
    SettingsService settings,
    CryptoService crypto)
{
    public const string SettingsKeyEnabled = "Oidc:Enabled";
    public const string SettingsKeyDisplayName = "Oidc:DisplayName";
    public const string SettingsKeyAuthority = "Oidc:Authority";
    public const string SettingsKeyClientId = "Oidc:ClientId";
    public const string SettingsKeyClientSecret = "Oidc:ClientSecret";
    public const string SettingsKeyScopes = "Oidc:Scopes";

    public async Task<bool> IsEnabledAsync()
    {
        return await settings.GetBoolAsync(SettingsKeyEnabled);
    }

    public async Task<string> GetDecryptedClientSecretAsync()
    {
        var enc = await settings.GetAsync(SettingsKeyClientSecret);
        if (string.IsNullOrWhiteSpace(enc)) return "";
        try
        {
            return crypto.Decrypt(enc);
        }
        catch
        {
            return enc;
        }
    }

    public async Task SaveOidcConfigAsync(bool enabled, string displayName, string authority, string clientId, string rawClientSecret, string scopes)
    {
        await settings.SetAsync(SettingsKeyEnabled, enabled ? "true" : "false");
        await settings.SetAsync(SettingsKeyDisplayName, string.IsNullOrWhiteSpace(displayName) ? "Enterprise SSO" : displayName);
        await settings.SetAsync(SettingsKeyAuthority, authority ?? "");
        await settings.SetAsync(SettingsKeyClientId, clientId ?? "");
        if (!string.IsNullOrWhiteSpace(rawClientSecret))
        {
            var enc = crypto.Encrypt(rawClientSecret);
            await settings.SetAsync(SettingsKeyClientSecret, enc);
        }
        await settings.SetAsync(SettingsKeyScopes, string.IsNullOrWhiteSpace(scopes) ? "openid profile email" : scopes);
    }

    public async Task<(bool Ok, string Message)> TestDiscoveryAsync(string authority, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(authority))
        {
            return (false, "Authority / Issuer URL cannot be empty.");
        }

        var baseUri = authority.TrimEnd('/');
        var discoveryUrl = $"{baseUri}/.well-known/openid-configuration";

        try
        {
            var http = httpClientFactory.CreateClient("OidcDiscovery");
            http.Timeout = TimeSpan.FromSeconds(10);
            using var response = await http.GetAsync(discoveryUrl, ct);

            if (!response.IsSuccessStatusCode)
            {
                return (false, $"OIDC discovery endpoint returned HTTP {(int)response.StatusCode}. URL: {discoveryUrl}");
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var issuer = root.TryGetProperty("issuer", out var iss) ? iss.GetString() : null;
            var authEndpoint = root.TryGetProperty("authorization_endpoint", out var auth) ? auth.GetString() : null;
            var tokenEndpoint = root.TryGetProperty("token_endpoint", out var tok) ? tok.GetString() : null;

            if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(authEndpoint))
            {
                return (false, "OIDC discovery document is missing required issuer or authorization_endpoint properties.");
            }

            return (true, $"Valid OIDC discovery document found for issuer: {issuer}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to reach OIDC discovery endpoint: {ex.Message}");
        }
    }

  public sealed record IdTokenValidationResult(bool Success, ClaimsPrincipal? Principal, string? Error);

  public async Task<IdTokenValidationResult> ValidateIdTokenAsync(
      string idToken,
      string authority,
      string clientId,
      string expectedNonce,
      CancellationToken ct = default)
  {
      if (string.IsNullOrWhiteSpace(idToken))
          return new IdTokenValidationResult(false, null, "Missing id_token.");
      if (string.IsNullOrWhiteSpace(authority) || string.IsNullOrWhiteSpace(clientId))
          return new IdTokenValidationResult(false, null, "OIDC is not fully configured.");
      if (string.IsNullOrWhiteSpace(expectedNonce))
          return new IdTokenValidationResult(false, null, "Missing OIDC nonce session.");

      var metadataAddress = $"{authority.TrimEnd('/')}/.well-known/openid-configuration";
      try
      {
          var http = httpClientFactory.CreateClient("OidcDiscovery");
          http.Timeout = TimeSpan.FromSeconds(15);
          var retriever = new HttpDocumentRetriever(http) { RequireHttps = metadataAddress.StartsWith("https://", StringComparison.OrdinalIgnoreCase) };
          var configManager = new ConfigurationManager<OpenIdConnectConfiguration>(
              metadataAddress,
              new OpenIdConnectConfigurationRetriever(),
              retriever);

          var oidcConfig = await configManager.GetConfigurationAsync(ct);
          var validationParameters = new TokenValidationParameters
          {
              ValidIssuer = oidcConfig.Issuer,
              ValidAudience = clientId,
              ValidateIssuer = true,
              ValidateAudience = true,
              ValidateLifetime = true,
              ValidateIssuerSigningKey = true,
              IssuerSigningKeys = oidcConfig.SigningKeys,
              ClockSkew = TimeSpan.FromMinutes(2)
          };

          var handler = new JwtSecurityTokenHandler();
          handler.InboundClaimTypeMap.Clear();
          var principal = handler.ValidateToken(idToken, validationParameters, out _);

          var nonce = principal.FindFirst("nonce")?.Value;
          if (string.IsNullOrWhiteSpace(nonce) || !string.Equals(nonce, expectedNonce, StringComparison.Ordinal))
              return new IdTokenValidationResult(false, null, "OIDC nonce claim mismatch.");

          return new IdTokenValidationResult(true, principal, null);
      }
      catch (SecurityTokenException ex)
      {
          return new IdTokenValidationResult(false, null, $"ID token validation failed: {ex.Message}");
      }
      catch (Exception ex)
      {
          return new IdTokenValidationResult(false, null, $"OIDC configuration error: {ex.Message}");
      }
  }
}
