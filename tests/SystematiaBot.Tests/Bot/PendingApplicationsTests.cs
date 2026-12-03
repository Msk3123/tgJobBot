using Shouldly;
using SystematiaBot.Bot.Jobs;
using SystematiaBot.Core.Abstractions;

namespace SystematiaBot.Tests.Bot;

public class PendingApplicationsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static PendingApplication Make(int vacancyId, DateTimeOffset preparedAt) =>
        new(vacancyId, 860822, "Letter", [new ScreeningAnswer(11, "2")], null, preparedAt);

    [Fact]
    public void Take_returns_the_application_and_removes_it()
    {
        var pending = new PendingApplications();
        pending.Put(Make(1, Now));

        var first = pending.Take(1, Now.AddMinutes(1));
        var second = pending.Take(1, Now.AddMinutes(1));

        first.ShouldNotBeNull();
        first.JobId.ShouldBe(860822);
        first.CoverLetter.ShouldBe("Letter");
        second.ShouldBeNull();
    }

    [Fact]
    public void Take_after_lifetime_returns_null()
    {
        var pending = new PendingApplications();
        pending.Put(Make(1, Now));

        pending.Take(1, Now + PendingApplications.Lifetime + TimeSpan.FromSeconds(1)).ShouldBeNull();
    }

    [Fact]
    public void Take_exactly_at_lifetime_still_works()
    {
        var pending = new PendingApplications();
        pending.Put(Make(1, Now));

        pending.Take(1, Now + PendingApplications.Lifetime).ShouldNotBeNull();
    }

    [Fact]
    public void Take_unknown_id_returns_null()
    {
        new PendingApplications().Take(42, Now).ShouldBeNull();
    }

    [Fact]
    public void Put_replaces_the_previous_preview_for_the_same_vacancy()
    {
        var pending = new PendingApplications();
        pending.Put(Make(1, Now));
        pending.Put(Make(1, Now) with { CoverLetter = "New letter" });

        pending.Take(1, Now)!.CoverLetter.ShouldBe("New letter");
    }

    [Fact]
    public void Drop_removes_the_application()
    {
        var pending = new PendingApplications();
        pending.Put(Make(1, Now));

        pending.Drop(1);

        pending.Take(1, Now).ShouldBeNull();
    }
}
