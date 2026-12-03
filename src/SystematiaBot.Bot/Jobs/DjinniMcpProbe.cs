using System.Text.Json;
using SystematiaBot.Bot.Hosting;
using SystematiaBot.Infrastructure.DjinniMcp;

namespace SystematiaBot.Bot.Jobs;

/// <summary>
/// On start: connects to Djinni's MCP server, lists its tools and writes their schemas to data/djinni-mcp-tools.json.
/// That file is the contract the next features are built against (no secrets in it), and the listing doubles as a
/// health check for /status.
/// </summary>
public sealed class DjinniMcpProbe(DjinniMcpClient client, DjinniMarketSnapshot market, AppPaths paths, ILogger<DjinniMcpProbe> logger) : BackgroundService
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
            await DumpSamplesOnceAsync(stoppingToken);

            // The first market snapshot is taken on its own after connecting; later ones on /market.
            var marketDir = Path.Combine(paths.Data, "market");
            if (!Directory.Exists(marketDir))
                await market.RunAsync(marketDir, null, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Djinni MCP probe failed: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The tool list has input schemas only, so the response shapes come from real answers: one call to each read-only
    /// tool, saved once to data/djinni-mcp-samples (personal data, git-ignored, never leaves the server).
    /// </summary>
    private async Task DumpSamplesOnceAsync(CancellationToken ct)
    {
        var dir = Path.Combine(paths.Data, "djinni-mcp-samples");
        if (Directory.Exists(dir))
            return;
        Directory.CreateDirectory(dir);

        async Task<JsonElement?> Dump(string tool, System.Text.Json.Nodes.JsonObject args)
        {
            try
            {
                var result = await client.CallToolAsync(tool, args, ct);
                await File.WriteAllTextAsync(Path.Combine(dir, tool + ".json"), Pretty(result), ct);
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, tool + ".error.txt"), ex.Message, ct);
                return null;
            }
        }

        await Dump("get_profile", []);
        var search = await Dump("search_jobs", new() { ["for_me"] = true, ["limit"] = 3 });
        var jobId = search is { } s ? FindJobId(Pretty(s)) : null;
        if (jobId is not null)
            await Dump("get_job", new() { ["job_id"] = jobId.Value });
        await Dump("list_conversations", new() { ["limit"] = 3 });
        await Dump("list_subscriptions", []);
        logger.LogInformation("Djinni MCP: response samples saved");
    }

    private static string Pretty(JsonElement e) => JsonSerializer.Serialize(e, new JsonSerializerOptions
        { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static long? FindJobId(string json)
    {
        var m = System.Text.RegularExpressions.Regex.Match(json, @"\\?""(?:job_id|id)\\?""\s*:\s*(\d+)");
        return m.Success ? long.Parse(m.Groups[1].Value) : null;
    }
}
