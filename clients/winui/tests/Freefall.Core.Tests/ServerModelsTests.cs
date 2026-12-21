using System.Net;
using System.Text;
using System.Text.Json;
using Freefall.Core.Providers;
using Freefall.Core.Settings;

namespace Freefall.Core.Tests;

public sealed class ServerModelsTests
{
    const string Listing = """
        {"object":"list","data":[
          {"id":"auto","name":"Auto","supports_vision":false},
          {"id":"claude-haiku-5.5","name":"Claude Haiku 5.5","supports_vision":true},
          {"id":"mystery"},
          {"id":"claude-haiku-5.5","supports_vision":true},
          {"id":" "},
          {"id":"qwen3-vl","capabilities":["completion","vision"]}
        ]}
        """;

    [Fact]
    public void Models_that_see_come_first_and_ones_that_cannot_are_marked()
    {
        var models = ServerModels.Parse(Listing);
        Assert.Equal(["claude-haiku-5.5", "qwen3-vl", "mystery", "auto"], models.Select(m => m.Id));
        Assert.Equal("claude-haiku-5.5 (Claude Haiku 5.5)", models[0].Label);
        Assert.Equal("mystery", models[2].Label);
        Assert.Equal("auto · can't see the screen", models[3].Label);
        Assert.Equal(["a", "b"], ServerModels.Parse("""[{"id":"a"},{"id":"b"}]""").Select(m => m.Id));
        Assert.Equal(["llava"], ServerModels.Parse("""{"models":[{"name":"llava"}]}""").Select(m => m.Id));
        Assert.Throws<JsonException>(() => ServerModels.Parse("""{"error":"nope"}"""));
    }

    [Fact]
    public async Task The_list_comes_from_the_server_with_the_key_only_when_one_is_saved()
    {
        var net = new ListHandler(HttpStatusCode.OK, Listing);
        using var models = new ServerModels(net);
        var ct = TestContext.Current.CancellationToken;

        var open = await models.ListAsync("http://127.0.0.1:8080/v1/", null, allowCleartext: false, ct);
        Assert.Null(open.Problem);
        Assert.Equal(4, open.Models.Count);
        Assert.Equal("http://127.0.0.1:8080/v1/models", net.Seen[0].Url);
        Assert.Null(net.Seen[0].Authorization);

        await models.ListAsync("https://llm.example.com/v1", "sk-test", allowCleartext: false, ct);
        Assert.Equal("Bearer sk-test", net.Seen[1].Authorization);
    }

    [Fact]
    public async Task Plain_http_to_another_computer_is_asked_only_when_allowed()
    {
        var net = new ListHandler(HttpStatusCode.OK, Listing);
        using var models = new ServerModels(net);
        var ct = TestContext.Current.CancellationToken;

        var refused = await models.ListAsync("http://100.68.126.8:18080/v1", "sk-test", allowCleartext: false, ct);
        Assert.Empty(refused.Models);
        Assert.Contains("Allow http:// to other computers", refused.Problem, StringComparison.Ordinal);
        Assert.Empty(net.Seen);

        var allowed = await models.ListAsync("http://100.68.126.8:18080/v1", null, allowCleartext: true, ct);
        Assert.Null(allowed.Problem);
        Assert.Single(net.Seen);

        Assert.Equal("Set the server's address first.", (await models.ListAsync(" ", null, true, ct)).Problem);
        Assert.Single(net.Seen);
    }

    [Fact]
    public async Task Failures_are_plain_words_that_never_echo_the_address()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var locked = new ServerModels(new ListHandler(HttpStatusCode.Unauthorized, "")))
        {
            Assert.StartsWith("The server wants a key", (await locked.ListAsync("http://localhost:1/v1", null, false, ct)).Problem, StringComparison.Ordinal);
        }
        using (var down = new ServerModels(new ListHandler(new HttpRequestException(HttpRequestError.ConnectionError, "refused: 10.1.2.3"))))
        {
            var r = await down.ListAsync("http://localhost:1/v1", null, false, ct);
            Assert.Equal("Could not connect. Is the server running at that address?", r.Problem);
        }
        using (var html = new ServerModels(new ListHandler(HttpStatusCode.OK, "<html>")))
        {
            Assert.Contains("not an OpenAI-style model list", (await html.ListAsync("http://localhost:1/v1", null, false, ct)).Problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_address_is_the_users_else_the_servers_usual_local_one()
    {
        var s = new AppSettings();
        Assert.Equal("http://localhost:11434/v1", ServerModels.BaseFor(s, ProviderCatalog.ByVendor("ollama")));
        Assert.Null(ServerModels.BaseFor(s, ProviderCatalog.ByVendor("openai-compatible")));
        s.BaseUrls["openai-compatible"] = " http://127.0.0.1:8080/v1 ";
        Assert.Equal("http://127.0.0.1:8080/v1", ServerModels.BaseFor(s, ProviderCatalog.ByVendor("openai-compatible")));
        Assert.True(ServerModels.Lists(ProviderCatalog.ByVendor("openai-compatible")));
        Assert.False(ServerModels.Lists(ProviderCatalog.ByVendor("openai")));
    }
}

file sealed class ListHandler : HttpMessageHandler
{
    readonly HttpStatusCode _status;
    readonly string _body = "";
    readonly Exception? _error;

    public ListHandler(HttpStatusCode status, string body) => (_status, _body) = (status, body);

    public ListHandler(Exception error) => _error = error;

    public List<(string Url, string? Authorization)> Seen { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Seen.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
        if (_error is not null)
        {
            throw _error;
        }
        return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
    }
}
