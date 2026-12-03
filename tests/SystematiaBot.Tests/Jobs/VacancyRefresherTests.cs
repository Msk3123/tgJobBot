using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Core.Entities;
using SystematiaBot.Core.Jobs;

namespace SystematiaBot.Tests.Jobs;

public class VacancyRefresherTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeRepository _repo = new();
    private readonly FakePages _pages = new();

    private VacancyRefresher Refresher() =>
        new(_repo, _pages, new FixedClock(), Options.Create(new JobOptions { StaleDays = 21 }), NullLogger<VacancyRefresher>.Instance);

    private VacancyRefresher Refresher(IDjinniBoard? board) =>
        new(_repo, _pages, new FixedClock(), Options.Create(new JobOptions { StaleDays = 21 }), NullLogger<VacancyRefresher>.Instance, board);

    private static Vacancy Make(string source, string id, DateTimeOffset? postedAt = null) => new()
    {
        Source = source,
        ExternalId = id,
        Url = source == "djinni" ? $"https://djinni.co/jobs/{id}-dotnet/" : $"https://www.linkedin.com/jobs/view/{id}/",
        Title = ".NET Developer",
        Status = VacancyStatus.New,
        FoundAt = Now.AddDays(-1),
        PostedAt = postedAt
    };

    [Fact]
    public async Task Inactive_djinni_page_archives_the_vacancy_as_closed()
    {
        var vacancy = Make("djinni", "1");
        _repo.Items.Add(vacancy);
        _pages.Pages[vacancy.Url] = new VacancyPage("T", "C", "D", IsInactive: true);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.Skipped);
        vacancy.FilterReason.ShouldBe(VacancyRefresher.ClosedReason);
        vacancy.IsInactive.ShouldBeTrue();
        vacancy.UpdatedAt.ShouldBe(Now);
        result.ShouldBe(new RefreshResult(Checked: 1, Closed: 1, Stale: 0, Kept: 0, Failed: 0));
        _repo.Saves.ShouldBe(1);
    }

    [Fact]
    public async Task Active_djinni_page_keeps_the_vacancy_unchanged()
    {
        var vacancy = Make("djinni", "2");
        _repo.Items.Add(vacancy);
        _pages.Pages[vacancy.Url] = new VacancyPage("T", "C", "D", IsInactive: false);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.New);
        vacancy.FilterReason.ShouldBeNull();
        vacancy.IsInactive.ShouldBeFalse();
        result.ShouldBe(new RefreshResult(1, 0, 0, 1, 0));
    }

    [Fact]
    public async Task Djinni_page_that_cannot_be_fetched_counts_as_failed_and_changes_nothing()
    {
        var vacancy = Make("djinni", "3");
        _repo.Items.Add(vacancy);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.New);
        vacancy.FilterReason.ShouldBeNull();
        vacancy.IsInactive.ShouldBeFalse();
        result.ShouldBe(new RefreshResult(1, 0, 0, 0, 1));
    }

    [Fact]
    public async Task Old_linkedin_vacancy_is_archived_as_stale_without_being_marked_inactive()
    {
        var vacancy = Make("linkedin", "10", postedAt: Now.AddDays(-30));
        _repo.Items.Add(vacancy);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.Skipped);
        vacancy.FilterReason.ShouldBe(VacancyRefresher.StaleReason(21));
        vacancy.IsInactive.ShouldBeFalse();
        result.ShouldBe(new RefreshResult(1, 0, 1, 0, 0));
        _pages.Requested.ShouldBeEmpty("LinkedIn pages are never fetched");
    }

    [Fact]
    public async Task Fresh_linkedin_vacancy_is_kept()
    {
        var vacancy = Make("linkedin", "11", postedAt: Now.AddDays(-3));
        _repo.Items.Add(vacancy);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.New);
        vacancy.FilterReason.ShouldBeNull();
        result.ShouldBe(new RefreshResult(1, 0, 0, 1, 0));
    }

    [Fact]
    public async Task Mixed_inbox_gives_matching_counts()
    {
        _repo.Items.Add(Make("linkedin", "20", postedAt: Now.AddDays(-40)));
        _repo.Items.Add(Make("linkedin", "21", postedAt: Now.AddDays(-2)));
        var closed = Make("djinni", "22");
        _repo.Items.Add(closed);
        _pages.Pages[closed.Url] = new VacancyPage(null, null, null, IsInactive: true);

        var result = await Refresher().RefreshAsync(CancellationToken.None);

        result.ShouldBe(new RefreshResult(Checked: 3, Closed: 1, Stale: 1, Kept: 1, Failed: 0));
    }

    [Fact]
    public async Task Configured_board_reporting_job_not_found_archives_it_without_fetching_the_page()
    {
        var vacancy = Make("djinni", "30");
        _repo.Items.Add(vacancy);
        var board = new FakeBoard { Configured = true };
        board.Jobs[30] = DjinniJob.NotFound(30);

        var result = await Refresher(board).RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.Skipped);
        vacancy.FilterReason.ShouldBe(VacancyRefresher.ClosedReason);
        vacancy.IsInactive.ShouldBeTrue();
        result.ShouldBe(new RefreshResult(Checked: 1, Closed: 1, Stale: 0, Kept: 0, Failed: 0));
        _pages.Requested.ShouldBeEmpty("the MCP board is asked instead of the page");
    }

    [Fact]
    public async Task Configured_board_reporting_job_found_keeps_the_vacancy()
    {
        var vacancy = Make("djinni", "31");
        _repo.Items.Add(vacancy);
        var board = new FakeBoard { Configured = true };
        board.Jobs[31] = new DjinniJob(31, Found: true);

        var result = await Refresher(board).RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.New);
        result.ShouldBe(new RefreshResult(1, 0, 0, 1, 0));
        _pages.Requested.ShouldBeEmpty();
    }

    [Fact]
    public async Task Configured_board_returning_null_counts_as_failed_and_changes_nothing()
    {
        var vacancy = Make("djinni", "32");
        _repo.Items.Add(vacancy);
        var board = new FakeBoard { Configured = true };

        var result = await Refresher(board).RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.New);
        vacancy.FilterReason.ShouldBeNull();
        vacancy.IsInactive.ShouldBeFalse();
        result.ShouldBe(new RefreshResult(1, 0, 0, 0, 1));
        _pages.Requested.ShouldBeEmpty();
    }

    [Fact]
    public async Task Unconfigured_board_falls_back_to_the_page_fetcher()
    {
        var vacancy = Make("djinni", "33");
        _repo.Items.Add(vacancy);
        _pages.Pages[vacancy.Url] = new VacancyPage("T", "C", "D", IsInactive: true);
        var board = new FakeBoard { Configured = false };

        var result = await Refresher(board).RefreshAsync(CancellationToken.None);

        vacancy.Status.ShouldBe(VacancyStatus.Skipped);
        vacancy.IsInactive.ShouldBeTrue();
        result.ShouldBe(new RefreshResult(1, 1, 0, 0, 0));
        _pages.Requested.ShouldBe([vacancy.Url]);
        board.Requested.ShouldBeEmpty();
    }

    private sealed class FakeBoard : IDjinniBoard
    {
        public bool Configured { get; init; }
        public Dictionary<long, DjinniJob> Jobs { get; } = [];
        public List<long> Requested { get; } = [];

        public bool IsConfigured => Configured;

        public Task<DjinniJob?> GetJobAsync(long jobId, CancellationToken ct)
        {
            Requested.Add(jobId);
            return Task.FromResult(Jobs.GetValueOrDefault(jobId));
        }

        public Task<IReadOnlyList<VacancyCandidate>> SearchForMeAsync(CancellationToken ct) => throw new NotImplementedException();

        public Task<ApplyResult> ApplyAsync(long jobId, string coverLetter, ApplyAttachment? cv, IReadOnlyList<ScreeningAnswer> answers, CancellationToken ct) =>
            throw new NotImplementedException();
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class FakePages : IVacancyPageFetcher
    {
        public Dictionary<string, VacancyPage> Pages { get; } = [];
        public List<string> Requested { get; } = [];

        public Task<VacancyPage?> FetchAsync(string url, CancellationToken ct)
        {
            Requested.Add(url);
            return Task.FromResult(Pages.GetValueOrDefault(url));
        }
    }

    private sealed class FakeRepository : IVacancyRepository
    {
        public List<Vacancy> Items { get; } = [];
        public int Saves { get; private set; }

        public Task<List<Vacancy>> GetByStatusAsync(IReadOnlyCollection<VacancyStatus> statuses, int skip, int take, CancellationToken ct) =>
            Task.FromResult(Items.Where(v => statuses.Contains(v.Status)).Skip(skip).Take(take).ToList());

        public Task SaveChangesAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public void Add(Vacancy vacancy) => throw new NotImplementedException();
        public Task<Vacancy?> GetAsync(int id, CancellationToken ct) => throw new NotImplementedException();
        public Task<Vacancy?> FindAsync(string source, string externalId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Vacancy?> FindByDedupKeyAsync(string dedupKey, DateTimeOffset since, CancellationToken ct) => throw new NotImplementedException();
        public Task<List<Vacancy>> GetFollowUpCandidatesAsync(DateTimeOffset appliedBefore, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> CountAsync(IReadOnlyCollection<VacancyStatus> statuses, CancellationToken ct) => throw new NotImplementedException();
        public Task<Dictionary<VacancyStatus, int>> GetCountsAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<List<Vacancy>> GetUnnotifiedAsync(CancellationToken ct) => throw new NotImplementedException();
    }
}
