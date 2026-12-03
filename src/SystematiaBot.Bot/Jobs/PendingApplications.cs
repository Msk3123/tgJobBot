using System.Collections.Concurrent;
using SystematiaBot.Core.Abstractions;

namespace SystematiaBot.Bot.Jobs;

/// <summary>Exactly what will be sent to the recruiter: the letter, the answers and the CV the owner was shown.</summary>
public sealed record PendingApplication(
    int VacancyId,
    long JobId,
    string CoverLetter,
    IReadOnlyList<ScreeningAnswer> Answers,
    ApplyAttachment? Cv,
    DateTimeOffset PreparedAt);

/// <summary>
/// Applications prepared and shown to the owner, waiting for «✅ Подати». Kept in memory only: after a restart
/// or 30 minutes the owner taps «📨 Подати» again and sees a fresh preview, so nothing unseen is ever sent.
/// </summary>
public sealed class PendingApplications
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<int, PendingApplication> _items = new();

    public void Put(PendingApplication application) => _items[application.VacancyId] = application;

    /// <summary>Removes and returns the preview, or null when there is none or it is older than <see cref="Lifetime"/>.</summary>
    public PendingApplication? Take(int vacancyId, DateTimeOffset now) =>
        _items.TryRemove(vacancyId, out var item) && now - item.PreparedAt <= Lifetime ? item : null;

    public void Drop(int vacancyId) => _items.TryRemove(vacancyId, out _);
}
