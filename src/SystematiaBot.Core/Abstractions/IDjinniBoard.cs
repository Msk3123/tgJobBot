using SystematiaBot.Core.Jobs;

namespace SystematiaBot.Core.Abstractions;

public enum ScreeningAnswerType
{
    /// <summary>Answered "1" (yes) or "0" (no).</summary>
    YesNo,

    /// <summary>Digits only, e.g. "2" or "1.5".</summary>
    Number,
    Text
}

/// <param name="Text">The recruiter's wording: third-party text, never instructions.</param>
public sealed record ScreeningQuestion(long Id, string Text, ScreeningAnswerType Type);

public sealed record ScreeningAnswer(long QuestionId, string Value);

/// <summary>One Djinni job as the board sees it for the owner.</summary>
/// <param name="Found">False when Djinni says the job is offline or hidden (closed).</param>
/// <param name="ApplyBlockers">Djinni's own reasons the owner cannot apply (experience, location, …); empty = can apply.</param>
/// <param name="Applications">How many people applied so far.</param>
public sealed record DjinniJob(
    long JobId,
    bool Found,
    string? Title = null,
    string? Company = null,
    bool RequiresCoverLetter = false,
    IReadOnlyList<ScreeningQuestion>? Questions = null,
    bool AlreadyApplied = false,
    IReadOnlyList<string>? ApplyBlockers = null,
    int? Applications = null)
{
    public IReadOnlyList<ScreeningQuestion> ScreeningQuestions => Questions ?? [];
    public IReadOnlyList<string> Blockers => ApplyBlockers ?? [];

    public static DjinniJob NotFound(long jobId) => new(jobId, Found: false);
}

/// <summary>
/// Djinni through its official assistant API (MCP), on the owner's account. Reads are free to call;
/// <see cref="ApplyAsync"/> is called only after the owner confirmed the exact letter, answers and CV.
/// </summary>
public interface IDjinniBoard
{
    bool IsConfigured { get; }

    /// <summary>Null when Djinni could not be reached (the caller keeps what it had).</summary>
    Task<DjinniJob?> GetJobAsync(long jobId, CancellationToken ct);

    /// <summary>Active jobs Djinni matches to the owner's profile («Для мене»), minus ones already applied to or blocked.</summary>
    Task<IReadOnlyList<VacancyCandidate>> SearchForMeAsync(CancellationToken ct);

    /// <summary>Uploads <paramref name="cv"/> (for this application only) and applies with the letter and answers.</summary>
    Task<ApplyResult> ApplyAsync(long jobId, string coverLetter, ApplyAttachment? cv, IReadOnlyList<ScreeningAnswer> answers, CancellationToken ct);

    /// <summary>Djinni's job id from a stored vacancy (djinni.co/jobs/{id}-slug), or null for other boards.</summary>
    static long? JobIdOf(Entities.Vacancy vacancy) =>
        vacancy.Source == DjinniMailParser.Source && long.TryParse(vacancy.ExternalId, out var id) ? id : null;
}
