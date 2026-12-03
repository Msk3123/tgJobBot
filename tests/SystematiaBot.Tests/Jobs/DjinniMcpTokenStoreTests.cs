using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using SystematiaBot.Infrastructure.DjinniMcp;

namespace SystematiaBot.Tests.Jobs;

public sealed class DjinniMcpTokenStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mcptoken").FullName;
    private readonly FakeHandler _handler = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FilePath => Path.Combine(_dir, "djinni-mcp.json");

    private DjinniMcpTokenStore Store(string? refreshToken, string? clientId = "client-1") =>
        new(new FakeFactory(_handler),
            Options.Create(new DjinniMcpOptions { ClientId = clientId, RefreshToken = refreshToken }),
            FilePath,
            NullLogger<DjinniMcpTokenStore>.Instance);

    private static string RefreshTokenSent(string body) => HttpUtility.ParseQueryString(body)["refresh_token"]!;

    [Fact]
    public async Task First_call_seeds_the_file_and_sends_the_seed_token()
    {
        var store = Store("seed+1/x");

        var access = await store.GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);

        access.ShouldBe("a1");
        _handler.Bodies.Count.ShouldBe(1);
        RefreshTokenSent(_handler.Bodies[0]).ShouldBe("seed+1/x");
        _handler.Bodies[0].ShouldContain("grant_type=refresh_token");
        _handler.Bodies[0].ShouldContain("client_id=client-1");
        File.Exists(FilePath).ShouldBeTrue();
    }

    [Fact]
    public async Task Rotated_refresh_token_is_saved_and_used_by_the_next_call()
    {
        var store = Store("seed-1");

        await store.GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);
        File.ReadAllText(FilePath).ShouldContain("r2");

        await store.GetAccessTokenAsync(forceRefresh: true, CancellationToken.None);

        _handler.Bodies.Count.ShouldBe(2);
        RefreshTokenSent(_handler.Bodies[1]).ShouldBe("r2");
    }

    [Fact]
    public async Task Cached_access_token_is_returned_without_another_request()
    {
        var store = Store("seed-1");

        var first = await store.GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);
        var second = await store.GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);

        second.ShouldBe(first);
        _handler.Bodies.Count.ShouldBe(1);
    }

    [Fact]
    public async Task New_seed_in_options_replaces_the_file_content()
    {
        await Store("seed-1").GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);
        File.ReadAllText(FilePath).ShouldContain("r2");

        await Store("seed-2").GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);

        RefreshTokenSent(_handler.Bodies[1]).ShouldBe("seed-2");
    }

    [Fact]
    public async Task Same_seed_in_a_new_instance_keeps_using_the_rotated_token()
    {
        await Store("seed-1").GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);

        await Store("seed-1").GetAccessTokenAsync(forceRefresh: false, CancellationToken.None);

        RefreshTokenSent(_handler.Bodies[1]).ShouldBe("r2");
    }

    [Fact]
    public async Task Unconfigured_options_throw()
    {
        await Should.ThrowAsync<DjinniMcpException>(() => Store(refreshToken: null, clientId: null).GetAccessTokenAsync(false, CancellationToken.None));
        _handler.Bodies.ShouldBeEmpty();
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.ShouldBe(DjinniMcpClient.HttpClientName);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Post);
            request.RequestUri!.ToString().ShouldBe(DjinniMcpOAuth.TokenEndpoint);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"a1","refresh_token":"r2","expires_in":3600}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
