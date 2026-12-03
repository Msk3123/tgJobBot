using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SystematiaBot.Infrastructure.DjinniMcp;

public sealed class DjinniMcpException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Keeps the Djinni MCP login alive. The refresh token from configuration only seeds data/djinni-mcp.json:
/// OAuth 2.1 servers may rotate refresh tokens on every use, so the newest one is written back to that file (mode 600)
/// and configuration is not read again until it carries a different token (a fresh <c>djinni-auth</c>).
/// </summary>
public sealed class DjinniMcpTokenStore(IHttpClientFactory httpFactory, IOptions<DjinniMcpOptions> options, string filePath, ILogger<DjinniMcpTokenStore> logger)
{
    private sealed record Stored(string ClientId, string RefreshToken, string SeedHash);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _expiresAt;

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt)
                return _accessToken;

            var stored = await LoadAsync(ct);
            DjinniMcpToken token;
            try
            {
                token = await DjinniMcpOAuth.RefreshAsync(httpFactory.CreateClient(DjinniMcpClient.HttpClientName), stored.ClientId, stored.RefreshToken, ct);
            }
            catch (DjinniMcpAuthException ex)
            {
                throw new DjinniMcpException("Доступ до Djinni більше не діє: запусти scripts/connect-djinni-mcp.ps1 ще раз", ex);
            }

            if (!string.IsNullOrEmpty(token.RefreshToken) && token.RefreshToken != stored.RefreshToken)
            {
                await SaveAsync(stored with { RefreshToken = token.RefreshToken }, ct);
                logger.LogDebug("Djinni MCP refresh token rotated");
            }

            _accessToken = token.AccessToken;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn - 120));
            return _accessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Stored> LoadAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (!o.IsConfigured)
            throw new DjinniMcpException("Djinni MCP не підключено: запусти scripts/connect-djinni-mcp.ps1");

        var seed = Hash(o.RefreshToken!);
        if (File.Exists(filePath))
        {
            var stored = JsonSerializer.Deserialize<Stored>(await File.ReadAllTextAsync(filePath, ct));
            if (stored is not null && stored.SeedHash == seed && stored.ClientId == o.ClientId)
                return stored;
        }

        var fresh = new Stored(o.ClientId!, o.RefreshToken!, seed);
        await SaveAsync(fresh, ct);
        return fresh;
    }

    private async Task SaveAsync(Stored stored, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var temp = filePath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(stored), ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, filePath, overwrite: true);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];
}
