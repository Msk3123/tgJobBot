using System.Text.Json;
using Shouldly;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Infrastructure.DjinniMcp;

namespace SystematiaBot.Tests.DjinniMcp;

public class DjinniMcpBoardParsingTests
{
    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // ---- ParseJob ----

    [Fact]
    public void ParseJob_reads_fields_and_unwraps_untrusted_content()
    {
        var result = Json("""
            {"content":[{"type":"text","text":"{}"}],"structuredContent":{"job_id":860822,
            "position":{"untrusted_recruiter_content":"Junior .NET Developer"},
            "url":"https://djinni.co/jobs/860822-x/",
            "company":{"name":{"untrusted_recruiter_content":"Acme"},"company_type":"product"},
            "requires_cover_letter":true,"screening_questions":[],"already_applied":false,
            "can_apply":true,"apply_blockers":[],"applications":2,"salary":null},"isError":false}
            """);

        var job = DjinniMcpBoard.ParseJob(860822, DjinniMcpBoard.Payload(result));

        job.JobId.ShouldBe(860822);
        job.Found.ShouldBeTrue();
        job.Title.ShouldBe("Junior .NET Developer");
        job.Company.ShouldBe("Acme");
        job.RequiresCoverLetter.ShouldBeTrue();
        job.AlreadyApplied.ShouldBeFalse();
        job.Applications.ShouldBe(2);
        job.Blockers.ShouldBeEmpty();
        job.ScreeningQuestions.ShouldBeEmpty();
    }

    [Fact]
    public void ParseJob_reads_blockers_given_as_strings_and_as_objects()
    {
        var payload = Json("""{"apply_blockers":["experience too low",{"message":"location mismatch"}]}""");

        var job = DjinniMcpBoard.ParseJob(1, payload);

        job.Blockers.ShouldBe(["experience too low", "location mismatch"]);
    }

    [Fact]
    public void ParseJob_marks_already_applied()
    {
        var job = DjinniMcpBoard.ParseJob(1, Json("""{"already_applied":true}"""));

        job.AlreadyApplied.ShouldBeTrue();
    }

    [Fact]
    public void ParseJob_reads_questions_with_their_types()
    {
        var payload = Json("""
            {"screening_questions":[
              {"question_id":11,"question":{"untrusted_recruiter_content":"Years with C#?"},"answer_type":"numeric"},
              {"question_id":12,"text":"Ready for test task?","answer_type":"boolean"},
              {"id":13,"title":"Why us?","type":"text"}
            ]}
            """);

        var job = DjinniMcpBoard.ParseJob(1, payload);

        job.Blockers.ShouldBeEmpty();
        job.ScreeningQuestions.Count.ShouldBe(3);
        job.ScreeningQuestions[0].ShouldBe(new ScreeningQuestion(11, "Years with C#?", ScreeningAnswerType.Number));
        job.ScreeningQuestions[1].ShouldBe(new ScreeningQuestion(12, "Ready for test task?", ScreeningAnswerType.YesNo));
        job.ScreeningQuestions[2].ShouldBe(new ScreeningQuestion(13, "Why us?", ScreeningAnswerType.Text));
    }

    [Fact]
    public void ParseJob_unreadable_question_adds_a_blocker_and_drops_all_questions()
    {
        var payload = Json("""
            {"screening_questions":[
              {"question_id":11,"question":"Fine one","answer_type":"text"},
              {"question":"No id here","answer_type":"text"}
            ]}
            """);

        var job = DjinniMcpBoard.ParseJob(1, payload);

        job.Blockers.ShouldContain(DjinniMcpBoard.UnreadableQuestions);
        job.ScreeningQuestions.ShouldBeEmpty();
    }

    [Fact]
    public void ParseJob_non_object_payload_is_found_but_blocked()
    {
        var job = DjinniMcpBoard.ParseJob(5, default);

        job.JobId.ShouldBe(5);
        job.Found.ShouldBeTrue();
        job.Blockers.ShouldNotBeEmpty();
    }

    // ---- ParseSearch ----

    private const string SearchResult = """
        {"structuredContent":{"items":[{"job_id":1,"position":{"untrusted_recruiter_content":"Junior .NET"},
        "company":{"untrusted_recruiter_content":"Acme"},"category":"dotnet","salary":null,"experience_years":1.0,
        "english_level":"intermediate","work_format":"full_remote","published_at":"2026-12-02T16:55:41.877574",
        "url":"https://djinni.co/jobs/1-junior-net/","applications":2,"has_applied":false,"can_apply":true,
        "can_apply_reason":null}],"total":1,"next_cursor":null},"isError":false}
        """;

    [Fact]
    public void ParseSearch_maps_items_to_vacancy_candidates()
    {
        var list = DjinniMcpBoard.ParseSearch(DjinniMcpBoard.Payload(Json(SearchResult)));

        var c = list.ShouldHaveSingleItem();
        c.Source.ShouldBe("djinni");
        c.ExternalId.ShouldBe("1");
        c.Url.ShouldBe("https://djinni.co/jobs/1-junior-net/");
        c.Title.ShouldBe("Junior .NET");
        c.Company.ShouldBe("Acme");
        c.ExperienceMonths.ShouldBe(12);
        c.PostedAt.ShouldNotBeNull();
        c.PostedAt!.Value.Offset.ShouldBe(TimeSpan.Zero);
        c.PostedAt.Value.ToString("yyyy-MM-dd HH:mm:ss").ShouldBe("2026-12-02 16:55:41");
        c.Details.ShouldNotBeNull();
        c.Details.ShouldContain("B1");
        c.Details.ShouldContain("Віддалено");
        c.Details.ShouldContain("2 відгуків");
    }

    [Fact]
    public void ParseSearch_skips_applied_and_unappliable_jobs()
    {
        var payload = Json("""
            {"items":[
              {"job_id":1,"position":"A","url":"https://djinni.co/jobs/1-a/","has_applied":true,"can_apply":true},
              {"job_id":2,"position":"B","url":"https://djinni.co/jobs/2-b/","has_applied":false,"can_apply":false},
              {"job_id":3,"position":"C","url":"https://djinni.co/jobs/3-c/","has_applied":false,"can_apply":true}
            ]}
            """);

        var list = DjinniMcpBoard.ParseSearch(payload);

        list.Select(c => c.ExternalId).ShouldBe(["3"]);
    }

    [Fact]
    public void ParseSearch_non_object_or_missing_items_is_empty()
    {
        DjinniMcpBoard.ParseSearch(default).ShouldBeEmpty();
        DjinniMcpBoard.ParseSearch(Json("[]")).ShouldBeEmpty();
        DjinniMcpBoard.ParseSearch(Json("""{"total":0}""")).ShouldBeEmpty();
        DjinniMcpBoard.ParseSearch(Json("""{"items":null}""")).ShouldBeEmpty();
    }

    // ---- ParseApply ----

    [Fact]
    public void ParseApply_thread_id_gives_inbox_url()
    {
        var result = DjinniMcpBoard.ParseApply(Json("""{"structuredContent":{"thread_id":555},"isError":false}"""));

        result.Outcome.ShouldBe(ApplyOutcome.Applied);
        result.InboxUrl.ShouldBe("https://djinni.co/my/inbox/555/");
    }

    [Fact]
    public void ParseApply_inbox_url_is_passed_through()
    {
        var result = DjinniMcpBoard.ParseApply(Json("""{"structuredContent":{"inbox_url":"https://djinni.co/my/inbox/9/"}}"""));

        result.Outcome.ShouldBe(ApplyOutcome.Applied);
        result.InboxUrl.ShouldBe("https://djinni.co/my/inbox/9/");
    }

    [Fact]
    public void ParseApply_applied_already_is_already_applied()
    {
        var result = DjinniMcpBoard.ParseApply(Json("""{"content":[{"type":"text","text":"applied_already: you applied"}],"isError":true}"""));

        result.Outcome.ShouldBe(ApplyOutcome.AlreadyApplied);
    }

    [Fact]
    public void ParseApply_job_not_found_is_not_available()
    {
        var result = DjinniMcpBoard.ParseApply(Json("""{"content":[{"type":"text","text":"Job not found"}],"isError":true}"""));

        result.Outcome.ShouldBe(ApplyOutcome.NotAvailable);
    }

    [Fact]
    public void ParseApply_other_refusal_is_rejected_with_detail()
    {
        var result = DjinniMcpBoard.ParseApply(Json("""{"content":[{"type":"text","text":"quiz_required: answer the questions"}],"isError":true}"""));

        result.Outcome.ShouldBe(ApplyOutcome.Rejected);
        result.Detail.ShouldNotBeNull();
        result.Detail.ShouldContain("quiz_required: answer the questions");
    }

    // ---- Payload / IsError / ErrorText ----

    [Fact]
    public void Payload_prefers_structured_content()
    {
        var payload = DjinniMcpBoard.Payload(Json("""{"content":[{"type":"text","text":"{\"a\":1}"}],"structuredContent":{"a":2}}"""));

        payload.GetProperty("a").GetInt32().ShouldBe(2);
    }

    [Fact]
    public void Payload_falls_back_to_json_in_first_text_block()
    {
        var payload = DjinniMcpBoard.Payload(Json("""{"content":[{"type":"text","text":"{\"job_id\":7}"}]}"""));

        payload.ValueKind.ShouldBe(JsonValueKind.Object);
        payload.GetProperty("job_id").GetInt32().ShouldBe(7);
    }

    [Fact]
    public void Payload_of_non_json_text_is_undefined()
    {
        var payload = DjinniMcpBoard.Payload(Json("""{"content":[{"type":"text","text":"Job not found"}]}"""));

        payload.ValueKind.ShouldBe(JsonValueKind.Undefined);
    }

    [Fact]
    public void IsError_and_ErrorText_read_the_result()
    {
        var error = Json("""{"content":[{"type":"text","text":"Job not found"}],"isError":true}""");
        var ok = Json("""{"structuredContent":{},"isError":false}""");

        DjinniMcpBoard.IsError(error).ShouldBeTrue();
        DjinniMcpBoard.IsError(ok).ShouldBeFalse();
        DjinniMcpBoard.ErrorText(error).ShouldBe("Job not found");
    }
}
