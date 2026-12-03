using System.Text;
using Shouldly;
using SystematiaBot.Infrastructure.DjinniMcp;

namespace SystematiaBot.Tests.Jobs;

public class DjinniMcpSseTests
{
    private static MemoryStream Stream(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Progress_notification_is_skipped_and_our_response_returned()
    {
        const string sse =
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"progress\":1}}\n" +
            "\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"answer\":\"ok\"}}\n" +
            "\n";

        using var doc = await DjinniMcpClient.ReadSseAsync(Stream(sse), 2, CancellationToken.None);

        doc.RootElement.GetProperty("result").GetProperty("answer").GetString().ShouldBe("ok");
    }

    [Fact]
    public async Task Multi_line_data_event_is_joined_into_one_message()
    {
        const string sse =
            "data: {\"jsonrpc\":\"2.0\",\n" +
            "data: \"id\":2,\n" +
            "data: \"result\":{\"answer\":\"joined\"}}\n" +
            "\n";

        using var doc = await DjinniMcpClient.ReadSseAsync(Stream(sse), 2, CancellationToken.None);

        doc.RootElement.GetProperty("result").GetProperty("answer").GetString().ShouldBe("joined");
    }

    [Fact]
    public async Task Last_event_without_a_trailing_blank_line_is_still_returned()
    {
        const string sse = "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"answer\":\"tail\"}}";

        using var doc = await DjinniMcpClient.ReadSseAsync(Stream(sse), 2, CancellationToken.None);

        doc.RootElement.GetProperty("result").GetProperty("answer").GetString().ShouldBe("tail");
    }

    [Fact]
    public async Task Stream_without_our_id_throws()
    {
        const string sse = "data: {\"jsonrpc\":\"2.0\",\"id\":5,\"result\":{}}\n\n";

        await Should.ThrowAsync<DjinniMcpException>(() => DjinniMcpClient.ReadSseAsync(Stream(sse), 2, CancellationToken.None));
    }
}
