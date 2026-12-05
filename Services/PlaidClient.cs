using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;

namespace SimpleBudget.Services;

public class PlaidClient(HttpClient http, IConfiguration config)
{
    public bool Configured => !string.IsNullOrWhiteSpace(config["Plaid:ClientId"]) && !string.IsNullOrWhiteSpace(config["Plaid:Secret"]);
    public async Task<JsonElement> Post(string path, object payload)
    {
        if (!Configured) throw new InvalidOperationException("Configure Plaid credentials first.");
        var environment = config["Plaid:Environment"] ?? "sandbox";
        if (environment is not ("sandbox" or "production")) throw new InvalidOperationException("Plaid environment must be sandbox or production.");
        var body = JsonSerializer.SerializeToNode(payload)!.AsObject();
        body["client_id"] = config["Plaid:ClientId"]; body["secret"] = config["Plaid:Secret"];
        using var response = await http.PostAsJsonAsync($"https://{environment}.plaid.com/{path}", body);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!response.IsSuccessStatusCode)
            throw new PlaidException(document.RootElement.TryGetProperty("error_code", out var code) ? code.GetString()! : "API_ERROR");
        return document.RootElement.Clone();
    }

    public Task<JsonElement> LinkToken(string userId, string? accessToken = null)
    {
        var webhook = config["Plaid:WebhookUrl"];
        if (!Uri.TryCreate(webhook, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new InvalidOperationException("Set Plaid:WebhookUrl to the public HTTPS /webhooks/plaid URL.");
        var payload = new Dictionary<string, object?> {
            ["user"] = new { client_user_id = userId }, ["client_name"] = "SimpleBudget", ["language"] = "en",
            ["country_codes"] = new[] { "US" }, ["webhook"] = webhook
        };
        if (accessToken is null) payload["products"] = new[] { "transactions" }; else payload["access_token"] = accessToken;
        if (!string.IsNullOrWhiteSpace(config["Plaid:RedirectUri"])) payload["redirect_uri"] = config["Plaid:RedirectUri"];
        return Post("link/token/create", payload);
    }

    public async Task<bool> Verify(string token, byte[] body)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var jwt = handler.ReadJwtToken(token);
            if (jwt.Header.Alg != "ES256" || string.IsNullOrWhiteSpace(jwt.Header.Kid)) return false;
            var response = await Post("webhook_verification_key/get", new { key_id = jwt.Header.Kid });
            var key = response.GetProperty("key");
            if (key.TryGetProperty("expired_at", out var expired) && expired.ValueKind != JsonValueKind.Null) return false;
            handler.ValidateToken(token, new TokenValidationParameters {
                ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = false,
                RequireExpirationTime = false, RequireSignedTokens = true, ValidateIssuerSigningKey = true,
                IssuerSigningKey = new JsonWebKey(key.GetRawText()), ValidAlgorithms = ["ES256"]
            }, out _);
            if (!jwt.Payload.TryGetValue("iat", out var issued) || !long.TryParse(issued.ToString(), out var seconds)) return false;
            var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (age < TimeSpan.FromSeconds(-30) || age > TimeSpan.FromMinutes(5)) return false;
            var claim = jwt.Claims.SingleOrDefault(x => x.Type == "request_body_sha256")?.Value;
            if (claim is null || claim.Length != 64) return false;
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(claim), SHA256.HashData(body));
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException or FormatException or JsonException or InvalidOperationException) { return false; }
    }
}

public class PlaidException(string code) : Exception($"Plaid request failed ({code}).")
{
    public string Code { get; } = code;
}
