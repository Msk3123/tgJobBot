using Shouldly;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Infrastructure.Jobs;

namespace SystematiaBot.Tests.Jobs;

public class DjinniApplyPageManualTests
{
    private const string Header = """<a href="/my/profile/">Профіль</a><a href="/my/inbox/">Чати</a><a href="/logout">Вийти</a>""";

    private static string FormWith(string extra) => $"""
        <form method="post" enctype="multipart/form-data" id="apply_form">
          <input type="hidden" name="apply" value="true">
          <input type="hidden" name="hidden_extra" value="x">
          <textarea name="message" id="message"></textarea>
          <input type="text" name="linkedin">
          <input type="file" name="cv_file">
          {extra}
          <button type="submit" name="job_apply">Відгукнутися</button>
          <input type="hidden" name="csrfmiddlewaretoken" value="tok123">
        </form>
        """;

    private static DjinniApplyPage Parse(string body) => DjinniApplyPage.Parse($"<html><body>{Header}{body}</body></html>");

    [Fact]
    public void Standard_form_alone_has_no_problem_and_no_extra_fields()
    {
        var page = Parse(FormWith(""));

        page.Problem.ShouldBeNull();
        page.ExtraFields.ShouldBeEmpty();
    }

    [Fact]
    public void Screening_textarea_needs_the_owner()
    {
        var page = Parse(FormWith("""<textarea name="answer_123"></textarea>"""));

        page.ExtraFields.ShouldContain("answer_123");
        page.Problem.ShouldNotBeNull().Outcome.ShouldBe(ApplyOutcome.NeedsManual);
    }

    [Fact]
    public void Screening_text_input_needs_the_owner()
    {
        var page = Parse(FormWith("""<input type="text" name="question_1">"""));

        page.ExtraFields.ShouldBe(["question_1"]);
        page.Problem.ShouldNotBeNull().Outcome.ShouldBe(ApplyOutcome.NeedsManual);
    }

    [Fact]
    public void Page_without_form_but_with_a_company_site_link_needs_manual_apply()
    {
        var page = Parse("""<a href="https://company.example/careers">Відгукнутися на сайті компанії</a>""");

        page.ExternalApplyUrl.ShouldBe("https://company.example/careers");
        page.Problem.ShouldNotBeNull().Outcome.ShouldBe(ApplyOutcome.NeedsManual);
    }

    [Fact]
    public void Conversation_link_wins_over_the_company_site_link()
    {
        var page = Parse("""<a href="https://company.example/careers">Відгукнутися на сайті компанії</a><a href="/my/inbox/123/">Перейти до чату</a>""");

        page.Problem.ShouldBe(new ApplyResult(ApplyOutcome.AlreadyApplied, "https://djinni.co/my/inbox/123/"));
    }
}
