using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystematiaBot.Infrastructure.DjinniMcp;

public sealed record DjinniMcpToken(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string? Scope);

public sealed class DjinniMcpAuthException(string message) : Exception(message);

/// <summary>
/// Djinni's official MCP server (https://djinni.co/mcp) uses standard OAuth 2.1, the same way Claude or ChatGPT connect to it:
/// the client registers itself (dynamic client registration, RFC 7591), the owner approves on djinni.co,
/// and the client gets an access token plus a refresh token. PKCE (S256) and a public client: no secret to keep.
/// Endpoints come from https://djinni.co/.well-known/oauth-authorization-server.
/// </summary>
public static class DjinniMcpOAuth
{
    public const string Resource = "https://djinni.co/mcp";
    public const string RegisterEndpoint = "https://djinni.co/oauth/register/";
    public const string AuthorizeEndpoint = "https://djinni.co/oauth/authorize/";
    public const string TokenEndpoint = "https://djinni.co/oauth/token/";

    /// <summary>Candidate-side scopes only: the recruiter ones (jobs:write, candidates:search) are not requested.</summary>
    public const string Scopes = "candidate:read candidate:apply candidate:profile applications:read applications:write";

    public static async Task<string> RegisterClientAsync(HttpClient http, string redirectUri, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["client_name"] = "Job Hunter bot",
            ["redirect_uris"] = new[] { redirectUri },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = "none",
            ["scope"] = Scopes
        };
        using var response = await http.PostAsJsonAsync(RegisterEndpoint, body, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new DjinniMcpAuthException($"Реєстрація клієнта: HTTP {(int)response.StatusCode} {Short(json)}");

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("client_id").GetString()
            ?? throw new DjinniMcpAuthException("Djinni не повернув client_id");
    }

    public static string BuildAuthorizeUrl(string clientId, string redirectUri, string state, string codeChallenge) =>
        AuthorizeEndpoint + "?" + string.Join("&", new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = Scopes,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = Resource
        }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    public static Task<DjinniMcpToken> ExchangeCodeAsync(HttpClient http, string clientId, string code, string verifier, string redirectUri, CancellationToken ct) =>
        PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["resource"] = Resource
        }, ct);

    /// <summary>The answer may carry a new refresh token (rotation): the caller must keep that one, the old one stops working.</summary>
    public static Task<DjinniMcpToken> RefreshAsync(HttpClient http, string clientId, string refreshToken, CancellationToken ct) =>
        PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["resource"] = Resource
        }, ct);

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    public static string CreateState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    private static async Task<DjinniMcpToken> PostTokenAsync(HttpClient http, Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new DjinniMcpAuthException($"Токен Djinni: HTTP {(int)response.StatusCode} {Short(json)}");

        return JsonSerializer.Deserialize<DjinniMcpToken>(json) ?? throw new DjinniMcpAuthException("Порожня відповідь token endpoint");
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Error bodies are OAuth error codes ("invalid_grant", …): short and free of secrets, but still trimmed.
    private static string Short(string body) => body.Length > 200 ? body[..200] : body;
}
