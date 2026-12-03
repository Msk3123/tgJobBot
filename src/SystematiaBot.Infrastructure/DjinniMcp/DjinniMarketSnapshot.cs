using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SystematiaBot.Infrastructure.DjinniMcp;

/// <param name="MaxJobs">How many cards to keep; 0 = only read the total count.</param>
public sealed record MarketQuery(string Name, JsonObject Arguments, int MaxJobs);

public sealed record MarketSnapshotResult(string Path, int Jobs, IReadOnlyDictionary<string, int?> Totals);

/// <summary>
/// A one-off picture of the job market from Djinni's search: every job a junior can apply to in the owner's category
/// plus C#/.NET and AI jobs from other categories, with full descriptions (get_job). Saved as JSON under data/market
/// for offline analysis: what is asked, how often, at what experience and English level. Read-only, owner-triggered.
/// </summary>
public sealed class DjinniMarketSnapshot(DjinniMcpClient client, ILogger<DjinniMarketSnapshot> logger)
{
    private const string AiKeywords = "LLM | \"AI engineer\" | RAG | OpenAI | GenAI | \"AI agent\" | \"machine learning\" | n8n | \"prompt engineering\"";
    private static readonly TimeSpan Politeness = TimeSpan.FromMilliseconds(300);

    public static IReadOnlyList<MarketQuery> QueriesFor(string category) =>
    [
        new("category_junior", new JsonObject { ["category"] = category, ["experience_years"] = 2 }, 400),
        new("csharp_junior", new JsonObject { ["keywords"] = "\"C#\" | .NET | \"ASP.NET\"", ["experience_years"] = 2 }, 300),
        new("ai_junior", new JsonObject { ["keywords"] = AiKeywords, ["experience_years"] = 2 }, 300),
        new("category_all", new JsonObject { ["category"] = category }, 0),
        new("category_no_experience", new JsonObject { ["category"] = category, ["experience_years"] = 0 }, 0),
        new("category_one_year", new JsonObject { ["category"] = category, ["experience_years"] = 1 }, 0),
        new("ai_all", new JsonObject { ["keywords"] = AiKeywords }, 0)
    ];

    public async Task<MarketSnapshotResult> RunAsync(string directory, Func<string, Task>? report, CancellationToken ct)
    {
        var category = await OwnCategoryAsync(ct);
        var queries = QueriesFor(category);
        var cards = new Dictionary<long, (JsonNode Card, SortedSet<string> Tags)>();
        var totals = new Dictionary<string, int?>();

        foreach (var query in queries)
        {
            var cursor = 0;
            var kept = 0;
            while (true)
            {
                var arguments = (JsonObject)query.Arguments.DeepClone();
                arguments["limit"] = 20;
                arguments["cursor"] = cursor;
                var result = await client.CallToolAsync("search_jobs", arguments, ct);
                if (DjinniMcpBoard.IsError(result))
                {
                    logger.LogWarning("Market query {Query}: {Error}", query.Name, DjinniMcpBoard.ErrorText(result));
                    totals[query.Name] = null;
                    break;
                }

                var payload = DjinniMcpBoard.Payload(result);
                totals[query.Name] = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var total) ? total : null;
                if (query.MaxJobs == 0 || payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    break;

                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("job_id", out var idElement) || idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id))
                        continue;
                    if (!cards.TryGetValue(id, out var entry))
                        cards[id] = entry = (JsonNode.Parse(item.GetRawText())!, new SortedSet<string>());
                    entry.Tags.Add(query.Name);
                    kept++;
                }

                if (kept >= query.MaxJobs || !payload.TryGetProperty("next_cursor", out var next) || next.ValueKind != JsonValueKind.Number || !next.TryGetInt32(out cursor))
                    break;
                await Task.Delay(Politeness, ct);
            }

            if (report is not null)
                await report($"🔎 {query.Name}: {totals.GetValueOrDefault(query.Name)?.ToString() ?? "?"} вакансій");
        }

        var jobs = new JsonArray();
        var done = 0;
        foreach (var (id, (card, tags)) in cards)
        {
            JsonNode? detail = null;
            try
            {
                var result = await client.CallToolAsync("get_job", new JsonObject { ["job_id"] = id }, ct);
                if (!DjinniMcpBoard.IsError(result) && DjinniMcpBoard.Payload(result) is { ValueKind: JsonValueKind.Object } payload)
                    detail = JsonNode.Parse(payload.GetRawText());
            }
            catch (DjinniMcpException ex)
            {
                logger.LogWarning("Market get_job {JobId}: {Error}", id, ex.Message);
            }

            jobs.Add(new JsonObject
            {
                ["job_id"] = id,
                ["tags"] = new JsonArray(tags.Select(tag => (JsonNode)tag).ToArray()),
                ["card"] = card.DeepClone(),
                ["detail"] = detail
            });

            if (++done % 25 == 0 && report is not null)
                await report($"📄 Описи: {done}/{cards.Count}");
            await Task.Delay(Politeness, ct);
        }

        var snapshot = new JsonObject
        {
            ["generated_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["category"] = category,
            ["queries"] = new JsonArray(queries.Select(q => (JsonNode)new JsonObject
            {
                ["name"] = q.Name,
                ["arguments"] = q.Arguments.DeepClone(),
                ["total"] = totals.GetValueOrDefault(q.Name)
            }).ToArray()),
            ["jobs"] = jobs
        };

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"djinni-{DateTime.UtcNow:yyyyMMdd-HHmm}.json");
        await File.WriteAllTextAsync(path, snapshot.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }), ct);
        logger.LogInformation("Market snapshot: {Jobs} jobs saved to {Path}", cards.Count, path);
        return new MarketSnapshotResult(path, cards.Count, totals);
    }

    /// <summary>The owner's own Djinni category (primary_keyword_cache in get_profile, e.g. ".NET"), the slug search_jobs expects.</summary>
    private async Task<string> OwnCategoryAsync(CancellationToken ct)
    {
        var profile = DjinniMcpBoard.Payload(await client.CallToolAsync("get_profile", [], ct));
        return FindString(profile, "primary_keyword_cache") is { Length: > 0 } category ? category : ".NET";
    }

    /// <summary>First string property with this name anywhere in the tree (get_profile nests the candidate object).</summary>
    public static string? FindString(JsonElement element, string name)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == name && property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString();
                    if (FindString(property.Value, name) is { } nested)
                        return nested;
                }

                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindString(item, name) is { } nested)
                        return nested;
                return null;
            default:
                return null;
        }
    }
}
