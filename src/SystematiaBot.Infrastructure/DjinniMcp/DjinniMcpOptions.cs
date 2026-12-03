namespace SystematiaBot.Infrastructure.DjinniMcp;

public sealed class DjinniMcpOptions
{
    public const string Section = "DjinniMcp";

    public string Url { get; set; } = DjinniMcpOAuth.Resource;

    /// <summary>From <c>djinni-auth</c>: the client registered for this bot.</summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// The refresh token from <c>djinni-auth</c>. It only seeds the token file in data/: Djinni may rotate refresh tokens,
    /// and the current one always lives in that file. A new value here (a fresh authorization) replaces the file.
    /// </summary>
    public string? RefreshToken { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(RefreshToken);
}
