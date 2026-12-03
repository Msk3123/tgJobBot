using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Core.Jobs;

namespace SystematiaBot.Infrastructure.DjinniMcp;

/// <summary>
/// <see cref="IDjinniBoard"/> over Djinni's MCP tools (get_job, search_jobs, upload_cv, apply_to_job).
/// Shapes follow data/djinni-mcp-tools.json and real answers; recruiter-written fields come wrapped as
/// {"untrusted_recruiter_content": "…"} and stay third-party text all the way to the prompt.
/// </summary>
public sealed class DjinniMcpBoard(DjinniMcpClient client, ILogger<DjinniMcpBoard> logger) : IDjinniBoard
{
    public const string UnreadableQuestions = "не вдалося прочитати питання рекрутера";

    public bool IsConfigured => client.IsConfigured;

    public async Task<DjinniJob?> GetJobAsync(long jobId, CancellationToken ct)
    {
        JsonElement result;
        try
        {
            result = await client.CallToolAsync("get_job", new JsonObject { ["job_id"] = jobId }, ct);
        }
        catch (DjinniMcpException ex)
        {
            logger.LogWarning("get_job {JobId} failed: {Error}", jobId, ex.Message);
            return null;
        }

        if (IsError(result))
        {
            var error = ErrorText(result);
            if (error.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return DjinniJob.NotFound(jobId);
            logger.LogWarning("get_job {JobId}: {Error}", jobId, error);
            return null;
        }

        return ParseJob(jobId, Payload(result), logger);
    }

    public async Task<IReadOnlyList<VacancyCandidate>> SearchForMeAsync(CancellationToken ct)
    {
        var result = await client.CallToolAsync("search_jobs", new JsonObject { ["for_me"] = true, ["limit"] = 20 }, ct);
        if (IsError(result))
            throw new DjinniMcpException("search_jobs: " + ErrorText(result));
        return ParseSearch(Payload(result));
    }

    public async Task<ApplyResult> ApplyAsync(long jobId, string coverLetter, ApplyAttachment? cv, IReadOnlyList<ScreeningAnswer> answers, CancellationToken ct)
    {
        try
        {
            long? cvId = null;
            if (cv is not null)
            {
                var upload = await client.CallToolAsync("upload_cv", new JsonObject
                {
                    ["file_name"] = cv.FileName,
                    ["content_base64"] = Convert.ToBase64String(cv.Content),
                    ["save_to_profile"] = false,
                    ["set_as_default"] = false
                }, ct);
                if (IsError(upload) || Long(Payload(upload), "cv_id") is not { } uploaded)
                    return new ApplyResult(ApplyOutcome.Failed, Detail: "Djinni не прийняв CV: " + Short(ErrorText(upload)));
                cvId = uploaded;
            }

            var arguments = new JsonObject
            {
                ["job_id"] = jobId,
                ["cover_letter"] = coverLetter,
                ["answers"] = new JsonArray(answers.Select(a => (JsonNode)new JsonObject { ["question_id"] = a.QuestionId, ["value"] = a.Value }).ToArray())
            };
            if (cvId is not null)
                arguments["cv_id"] = cvId;

            var result = await client.CallToolAsync("apply_to_job", arguments, ct);
            var outcome = ParseApply(result);
            logger.LogInformation("apply_to_job {JobId}: {Outcome} {Detail}", jobId, outcome.Outcome, outcome.Detail);
            return outcome;
        }
        catch (DjinniMcpException ex) when (ex.InnerException is DjinniMcpAuthException)
        {
            return new ApplyResult(ApplyOutcome.SessionExpired, Detail: ex.Message);
        }
        catch (DjinniMcpException ex)
        {
            logger.LogWarning("apply_to_job {JobId} failed: {Error}", jobId, ex.Message);
            return new ApplyResult(ApplyOutcome.Failed, Detail: ex.Message);
        }
    }

    public static ApplyResult ParseApply(JsonElement result)
    {
        if (IsError(result))
        {
            var error = ErrorText(result);
            if (error.Contains("applied_already", StringComparison.OrdinalIgnoreCase))
                return new ApplyResult(ApplyOutcome.AlreadyApplied);
            if (error.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return new ApplyResult(ApplyOutcome.NotAvailable, Detail: "вакансію закрито");
            return new ApplyResult(ApplyOutcome.Rejected, Detail: Short(error));
        }

        var payload = Payload(result);
        var inbox = Str(payload, "inbox_url")
                    ?? (Long(payload, "thread_id") is { } thread ? $"https://djinni.co/my/inbox/{thread}/" : null);
        return new ApplyResult(ApplyOutcome.Applied, inbox);
    }

    public static DjinniJob ParseJob(long jobId, JsonElement job, ILogger? logger = null)
    {
        if (job.ValueKind != JsonValueKind.Object)
            return new DjinniJob(jobId, Found: true, ApplyBlockers: ["незрозуміла відповідь Djinni"]);

        var blockers = new List<string>();
        if (job.TryGetProperty("apply_blockers", out var b) && b.ValueKind == JsonValueKind.Array)
            blockers.AddRange(b.EnumerateArray().Select(BlockerText).Where(t => t.Length > 0));

        var questions = new List<ScreeningQuestion>();
        if (job.TryGetProperty("screening_questions", out var qs) && qs.ValueKind == JsonValueKind.Array && qs.GetArrayLength() > 0)
        {
            // The schema says only "question_id from get_job": the rest of the shape is read leniently and logged once seen.
            logger?.LogInformation("Djinni job {JobId} screening questions: {Json}", jobId, qs.GetRawText());
            foreach (var q in qs.EnumerateArray())
            {
                var id = Long(q, "question_id") ?? Long(q, "id");
                var text = Untrusted(q, "question") ?? Untrusted(q, "text") ?? Untrusted(q, "title") ?? Untrusted(q, "label");
                if (id is null || string.IsNullOrWhiteSpace(text))
                {
                    blockers.Add(UnreadableQuestions);
                    questions.Clear();
                    break;
                }

                var type = (Str(q, "answer_type") ?? Str(q, "type"))?.ToLowerInvariant() switch
                {
                    "boolean" or "bool" or "yes_no" => ScreeningAnswerType.YesNo,
                    "numeric" or "number" or "integer" => ScreeningAnswerType.Number,
                    _ => ScreeningAnswerType.Text
                };
                questions.Add(new ScreeningQuestion(id.Value, text.Trim(), type));
            }
        }

        return new DjinniJob(
            jobId,
            Found: true,
            Title: Untrusted(job, "position"),
            Company: job.TryGetProperty("company", out var company) ? Untrusted(company, "name") ?? Untrusted(job, "company") : null,
            RequiresCoverLetter: Bool(job, "requires_cover_letter"),
            Questions: questions,
            AlreadyApplied: Bool(job, "already_applied"),
            ApplyBlockers: blockers,
            Applications: (int?)Long(job, "applications"));
    }

    public static IReadOnlyList<VacancyCandidate> ParseSearch(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<VacancyCandidate>();
        foreach (var item in items.EnumerateArray())
        {
            if (Long(item, "job_id") is not { } id || Str(item, "url") is not { } url || Untrusted(item, "position") is not { } title)
                continue;
            if (Bool(item, "has_applied") || item.TryGetProperty("can_apply", out var can) && can.ValueKind == JsonValueKind.False)
                continue;

            var years = Double(item, "experience_years");
            DateTimeOffset? posted = Str(item, "published_at") is { } p
                && DateTimeOffset.TryParse(p, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

            list.Add(new VacancyCandidate(
                DjinniMailParser.Source,
                id.ToString(CultureInfo.InvariantCulture),
                url,
                title.Trim(),
                Company: Untrusted(item, "company"),
                Salary: Salary(item),
                Details: Details(item, years),
                PostedAt: posted,
                ExperienceMonths: years is { } y ? (int)Math.Round(y * 12) : null));
        }

        return list;
    }

    private static string? Details(JsonElement item, double? years)
    {
        var parts = new List<string>();
        if (years is { } y)
            parts.Add(y <= 0 ? "без досвіду" : $"{y.ToString("0.#", CultureInfo.InvariantCulture)} р. досвіду");
        if (Str(item, "english_level") is { } english)
            parts.Add(english switch
            {
                "no_english" => "без англійської",
                "basic" => "A1",
                "pre" => "A2",
                "intermediate" => "B1",
                "upper" => "B2",
                "fluent" => "C1",
                "proficient" => "C2",
                "native" => "native",
                _ => english
            });
        if (Str(item, "work_format") is { } format)
            parts.Add(format switch
            {
                "full_remote" => "Віддалено",
                "partly_remote" => "Гібрид",
                "office" => "Офіс",
                _ => format
            });
        if (Long(item, "applications") is { } applications)
            parts.Add($"{applications} відгуків");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string? Salary(JsonElement item)
    {
        if (!item.TryGetProperty("salary", out var salary))
            return null;
        if (salary.ValueKind == JsonValueKind.String)
            return salary.GetString();
        if (salary.ValueKind != JsonValueKind.Object)
            return null;

        var from = Long(salary, "min") ?? Long(salary, "from");
        var to = Long(salary, "max") ?? Long(salary, "to");
        return (from, to) switch
        {
            ({ } a, { } b) when a != b => $"${a}–{b}",
            ({ } a, _) => $"${a}",
            (_, { } b) => $"до ${b}",
            _ => null
        };
    }

    /// <summary>The tool's data: structuredContent, or the first text block when that is JSON.</summary>
    public static JsonElement Payload(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object)
            return structured;

        var text = FirstText(result);
        if (text is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }

        return default;
    }

    public static bool IsError(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;

    /// <summary>Everything the error says (text blocks and structured fields), for code matching and the owner's message.</summary>
    public static string ErrorText(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            return "";
        var sb = new StringBuilder();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var block in content.EnumerateArray())
                if (Str(block, "text") is { } t)
                    sb.Append(t).Append(' ');
        if (result.TryGetProperty("structuredContent", out var s) && s.ValueKind == JsonValueKind.Object)
            foreach (var key in new[] { "code", "error", "message", "detail" })
                if (Str(s, key) is { } v && !sb.ToString().Contains(v))
                    sb.Append(v).Append(' ');
        return sb.ToString().Trim();
    }

    private static string? FirstText(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Select(b => Str(b, "text")).FirstOrDefault(t => t is not null)
            : null;

    private static string BlockerText(JsonElement blocker) => blocker.ValueKind switch
    {
        JsonValueKind.String => blocker.GetString() ?? "",
        JsonValueKind.Object => Str(blocker, "message") ?? Str(blocker, "reason") ?? Str(blocker, "text") ?? Str(blocker, "code") ?? blocker.GetRawText(),
        _ => blocker.GetRawText()
    };

    /// <summary>A recruiter-written field: {"untrusted_recruiter_content": "…"} or a plain string.</summary>
    private static string? Untrusted(JsonElement owner, string name)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("untrusted_recruiter_content", out var inner))
            value = inner;
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    }

    private static string? Str(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
            : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : null
            : null;

    private static double? Double(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool Bool(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Short(string text) => text.Length > 300 ? text[..300] + "…" : text;
}

/// <summary>«Для мене» on Djinni as one more feed through the same intake (prefilter, scoring, dedup by job id).</summary>
public sealed class DjinniMcpFeed(IDjinniBoard board) : IVacancyFeed
{
    public string Source => "djinni-mcp";

    public Task<IReadOnlyList<VacancyCandidate>> FetchAsync(CancellationToken ct) =>
        board.IsConfigured ? board.SearchForMeAsync(ct) : Task.FromResult<IReadOnlyList<VacancyCandidate>>([]);
}
