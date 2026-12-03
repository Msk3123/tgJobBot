using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Core.Entities;

namespace SystematiaBot.Core.Jobs;

/// <param name="Unsure">Questions the profile does not answer directly: the owner should read these twice.</param>
/// <param name="UngroundedSkills">Technologies the text answers mention that the profile does not.</param>
public sealed record ScreeningAnswers(
    IReadOnlyList<ScreeningAnswer> Answers,
    IReadOnlyList<long> Unsure,
    IReadOnlyList<string> UngroundedSkills);

/// <summary>
/// Drafts answers to a Djinni vacancy's screening questions from the owner's profile. Nothing is sent from here:
/// the owner sees every answer before the application goes out.
/// </summary>
public sealed partial class ScreeningAnswerer(ILlmClient llm, IPromptStore prompts, ILogger<ScreeningAnswerer> logger)
{
    public const int MaxTextAnswer = 2000;

    /// <summary>Null when the model could not produce a valid answer for every question (the owner then answers on the site).</summary>
    public async Task<ScreeningAnswers?> AnswerAsync(string profile, Vacancy vacancy, IReadOnlyList<ScreeningQuestion> questions, CancellationToken ct)
    {
        if (questions.Count == 0)
            return new ScreeningAnswers([], [], []);

        var system = prompts.Render("screening_answers", new Dictionary<string, string> { ["profile"] = profile });
        var user = VacancyPrompt.Render(vacancy) + "\n" + RenderQuestions(questions);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var response = await llm.CompleteAsync(new LlmRequest("screening_answers", system, user, MaxOutputTokens: 3000), ct);
            var dto = LlmJson.TryParse<AnswersDto>(response.Text);
            if (Validate(questions, dto, out var answers, out var unsure, out var problem))
            {
                var ungrounded = answers
                    .Where(a => questions.First(q => q.Id == a.QuestionId).Type == ScreeningAnswerType.Text)
                    .SelectMany(a => SkillGrounding.FindUngrounded(a.Value, profile))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return new ScreeningAnswers(answers, unsure, ungrounded);
            }

            logger.LogWarning("Screening answers invalid (attempt {Attempt}): {Problem}", attempt, problem);
        }

        return null;
    }

    public static string RenderQuestions(IReadOnlyList<ScreeningQuestion> questions)
    {
        var sb = new StringBuilder("<screening_questions>\n");
        foreach (var q in questions)
        {
            var type = q.Type switch
            {
                ScreeningAnswerType.YesNo => "yes_no",
                ScreeningAnswerType.Number => "number",
                _ => "text"
            };
            sb.Append($"<question id=\"{q.Id}\" type=\"{type}\">").Append(q.Text.Replace("</question>", "")).Append("</question>\n");
        }

        return sb.Append("</screening_questions>").ToString();
    }

    /// <summary>Every question answered once, in the shape Djinni accepts: "1"/"0", a plain number, or text up to 2000 characters.</summary>
    public static bool Validate(IReadOnlyList<ScreeningQuestion> questions, AnswersDto? dto, out List<ScreeningAnswer> answers, out List<long> unsure, out string? problem)
    {
        answers = [];
        unsure = [];
        problem = null;
        if (dto?.Answers is not { Count: > 0 } items)
        {
            problem = "no answers";
            return false;
        }

        foreach (var question in questions)
        {
            var item = items.FirstOrDefault(i => i.QuestionId == question.Id);
            var value = Normalize(question.Type, item?.Text);
            if (value is null)
            {
                problem = $"question {question.Id}: invalid or missing value";
                return false;
            }

            answers.Add(new ScreeningAnswer(question.Id, value));
            if (item!.Unsure)
                unsure.Add(question.Id);
        }

        return true;
    }

    public static string? Normalize(ScreeningAnswerType type, string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        switch (type)
        {
            case ScreeningAnswerType.YesNo:
                return value.ToLowerInvariant() switch
                {
                    "1" or "yes" or "так" or "true" => "1",
                    "0" or "no" or "ні" or "false" => "0",
                    _ => null
                };
            case ScreeningAnswerType.Number:
                var match = NumberPattern().Match(value);
                if (!match.Success)
                    return null;
                var number = decimal.Parse(match.Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                return number.ToString("0.##", CultureInfo.InvariantCulture);
            default:
                return value.Length > MaxTextAnswer ? value[..MaxTextAnswer].TrimEnd() : value;
        }
    }

    [GeneratedRegex(@"^\d+(?:[.,]\d+)?$")]
    private static partial Regex NumberPattern();

    public sealed record AnswersDto(List<AnswerDto>? Answers);

    public sealed record AnswerDto(
        [property: JsonPropertyName("question_id"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long QuestionId,
        [property: JsonPropertyName("value")] JsonElement Value,
        [property: JsonPropertyName("unsure")] bool Unsure = false)
    {
        /// <summary>Models answer "2" or 2 or true interchangeably; all of them become text here.</summary>
        public string? Text => Value.ValueKind switch
        {
            JsonValueKind.String => Value.GetString(),
            JsonValueKind.Number => Value.GetRawText(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => null
        };
    }
}
