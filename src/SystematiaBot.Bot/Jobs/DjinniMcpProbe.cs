using System.Text.Json;
using SystematiaBot.Bot.Hosting;
using SystematiaBot.Infrastructure.DjinniMcp;

namespace SystematiaBot.Bot.Jobs;

/// <summary>
/// On start: connects to Djinni's MCP server, lists its tools and writes their schemas to data/djinni-mcp-tools.json.
/// That file is the contract the next features are built against (no secrets in it), and the listing doubles as a
/// health check for /status.
/// </summary>
public sealed class DjinniMcpProbe(DjinniMcpClient client, AppPaths paths, ILogger<DjinniMcpProbe> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!client.IsConfigured)
            return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            var tools = await client.ListToolsAsync(stoppingToken);
            var dump = tools.Select(t => new { t.Name, t.Description, t.InputSchema });
            await File.WriteAllTextAsync(Path.Combine(paths.Data, "djinni-mcp-tools.json"),
                JsonSerializer.Serialize(dump, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                stoppingToken);
            logger.LogInformation("Djinni MCP: {Count} tools: {Names}", tools.Count, string.Join(", ", tools.Select(t => t.Name)));
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Djinni MCP probe failed: {Error}", ex.Message);
        }
    }
}
