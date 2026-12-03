using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Core.Entities;

namespace SystematiaBot.Core.Jobs;

/// <param name="Closed">Closed on the board itself (Djinni says "неактивна" or the page is gone).</param>
/// <param name="Stale">Older than Jobs:StaleDays on a board the bot cannot check (LinkedIn, DOU).</param>
public sealed record RefreshResult(int Checked, int Closed, int Stale, int Kept, int Failed);

/// <summary>
/// Clears the inbox of vacancies that are no longer real: closed Djinni postings are archived after asking Djinni
/// (its assistant API when connected, else the public page), and postings from boards the bot must not or cannot open are archived once they are older than Jobs:StaleDays.
/// Archived means Status=Skipped with the reason in FilterReason, so "↩️ Повернути в нові" undoes it.
/// </summary>
public sealed class VacancyRefresher(
    IVacancyRepository vacancies,
    IVacancyPageFetcher pages,
    IClock clock,
    IOptions<JobOptions> options,
    ILogger<VacancyRefresher> logger,
    IDjinniBoard? board = null)
{
    public static readonly VacancyStatus[] OpenStatuses = [VacancyStatus.New, VacancyStatus.Drafted];
    private const int MaxChecked = 300;

    /// <summary>Pause between Djinni page requests: a few dozen pages, not a crawl.</summary>
    private static readonly TimeSpan Politeness = TimeSpan.FromMilliseconds(400);

    public async Task<RefreshResult> RefreshAsync(CancellationToken ct)
    {
        var open = await vacancies.GetByStatusAsync(OpenStatuses, 0, MaxChecked, ct);
        var staleAfter = TimeSpan.FromDays(Math.Max(1, options.Value.StaleDays));
        int closed = 0, stale = 0, kept = 0, failed = 0;

        foreach (var vacancy in open)
        {
            if (board is { IsConfigured: true } && IDjinniBoard.JobIdOf(vacancy) is { } jobId)
            {
                DjinniJob? job;
                try
                {
                    job = await board.GetJobAsync(jobId, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Refresh: Djinni job {JobId} failed: {Error}", jobId, ex.Message);
                    job = null;
                }

                if (job is null)
                    failed++;
                else if (!job.Found)
                {
                    Archive(vacancy, ClosedReason, inactive: true);
                    closed++;
                }
                else
                    kept++;

                await Task.Delay(Politeness, ct);
                continue;
            }

            if (vacancy.Source == DjinniMailParser.Source)
            {
                VacancyPage? page;
                try
                {
                    page = await pages.FetchAsync(vacancy.Url, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Refresh: page of #{Id} failed: {Error}", vacancy.Id, ex.Message);
                    page = null;
                }

                if (page is null)
                    failed++;
                else if (page.IsInactive)
                {
                    Archive(vacancy, ClosedReason, inactive: true);
                    closed++;
                }
                else
                    kept++;

                await Task.Delay(Politeness, ct);
                continue;
            }

            if (VacancyPriority.Age(vacancy, clock.UtcNow) > staleAfter)
            {
                Archive(vacancy, StaleReason(options.Value.StaleDays), inactive: false);
                stale++;
            }
            else
                kept++;
        }

        await vacancies.SaveChangesAsync(ct);
        logger.LogInformation("Refresh: {Checked} checked, {Closed} closed, {Stale} stale, {Kept} kept, {Failed} failed",
            open.Count, closed, stale, kept, failed);
        return new RefreshResult(open.Count, closed, stale, kept, failed);
    }

    public const string ClosedReason = "вакансію закрито";

    public static string StaleReason(int days) => $"старіша за {days} дн, перевірити не можна";

    private void Archive(Vacancy vacancy, string reason, bool inactive)
    {
        vacancy.Status = VacancyStatus.Skipped;
        vacancy.FilterReason = reason;
        vacancy.IsInactive = vacancy.IsInactive || inactive;
        vacancy.Notified = true;
        vacancy.UpdatedAt = clock.UtcNow;
    }
}
