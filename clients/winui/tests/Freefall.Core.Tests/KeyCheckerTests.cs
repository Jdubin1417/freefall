using System.Net;
using Freefall.Core.Providers;
using Freefall.Core.Settings;

namespace Freefall.Core.Tests;

public sealed class KeyCheckerTests
{
    const string Key = "sk-test-0123456789abcdefSECRET";

    static KeyCheckPlan.Send Sent(KeyCheckPlan plan) => Assert.IsType<KeyCheckPlan.Send>(plan);

    [Fact]
    public void Each_provider_is_checked_where_the_brain_sends_its_key()
    {
        var openai = Sent(KeyChecker.Plan("openai", Key));
        Assert.Equal("https://api.openai.com/v1/models", openai.Url.ToString());
        Assert.Equal("Bearer " + Key, openai.Headers["Authorization"]);
        Assert.False(openai.Custom);

        var anthropic = Sent(KeyChecker.Plan("anthropic", Key));
        Assert.Equal("https://api.anthropic.com/v1/models", anthropic.Url.ToString());
        Assert.Equal(Key, anthropic.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", anthropic.Headers["anthropic-version"]);

        var gemini = Sent(KeyChecker.Plan("gemini", Key));
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models", gemini.Url.ToString());
        Assert.Equal(Key, gemini.Headers["x-goog-api-key"]);
        Assert.DoesNotContain(Key, gemini.Url.ToString(), StringComparison.Ordinal);

        Assert.Equal("https://openrouter.ai/api/v1/key", Sent(KeyChecker.Plan("openrouter", Key)).Url.ToString());
        Assert.Equal("https://api.deepseek.com/models", Sent(KeyChecker.Plan("DeepSeek", " " + Key + "\n")).Url.ToString());
        Assert.DoesNotContain(Key, Sent(KeyChecker.Plan("openai", Key)).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void No_key_or_a_provider_without_a_check_is_no_check()
    {
        Assert.IsType<KeyCheckPlan.None>(KeyChecker.Plan("openai", "  "));
        Assert.IsType<KeyCheckPlan.None>(KeyChecker.Plan("ollama", Key));
        Assert.IsType<KeyCheckPlan.None>(KeyChecker.Plan("fake", Key));
    }

    [Fact]
    public void A_custom_base_url_gets_the_key_only_when_the_brain_would_send_it()
    {
        var gateway = Sent(KeyChecker.Plan("openai", Key, "https://gateway.example.com/v1/"));
        Assert.Equal("https://gateway.example.com/v1/models", gateway.Url.ToString());
        Assert.True(gateway.Custom);

        // The company's own address is not custom.
        Assert.False(Sent(KeyChecker.Plan("openai", Key, "https://api.openai.com/v1")).Custom);

        Assert.IsType<KeyCheckPlan.SaveUnchecked>(KeyChecker.Plan("openai", Key, "http://gateway.example.com/v1"));
        Assert.IsType<KeyCheckPlan.SaveUnchecked>(KeyChecker.Plan("openai", Key, "https://user:pw@gateway.example.com/v1"));
        Assert.True(Sent(KeyChecker.Plan("openai", Key, "http://gateway.example.com/v1", allowCleartext: true)).Custom);
        Assert.True(Sent(KeyChecker.Plan("openai", Key, "http://127.0.0.1:4000/v1")).Custom);

        // An OpenAI-compatible server is always the user's own.
        var local = Sent(KeyChecker.Plan("openai-compatible", Key));
        Assert.Equal("http://localhost:8000/v1/models", local.Url.ToString());
        Assert.True(local.Custom);
    }

    [Theory]
    [InlineData("https://example.com/v1", false, true)]
    [InlineData("http://localhost:11434/v1", false, true)]
    [InlineData("http://localhost.:11434/v1", false, true)]
    [InlineData("http://127.0.0.1:8000", false, true)]
    [InlineData("http://[::1]:8000/v1", false, true)]
    [InlineData("http://[::ffff:127.0.0.1]:8000/v1", false, true)]
    [InlineData("http://192.168.1.5:8000/v1", false, false)]
    [InlineData("http://192.168.1.5:8000/v1", true, true)]
    [InlineData("https://a:b@example.com/v1", false, false)]
    [InlineData("ftp://example.com/v1", false, false)]
    [InlineData("example.com/v1", false, false)]
    [InlineData("", false, false)]
    public void Brain_allows_the_same_base_urls_as_check_base_url(string url, bool cleartext, bool allowed) =>
        Assert.Equal(allowed, KeyChecker.BrainAllows(url, cleartext));

    [Theory]
    [InlineData(200, false, KeyVerdict.Verified)]
    [InlineData(204, true, KeyVerdict.Verified)]
    [InlineData(401, false, KeyVerdict.Invalid)]
    [InlineData(403, true, KeyVerdict.Invalid)]
    [InlineData(402, false, KeyVerdict.Limited)]
    [InlineData(429, true, KeyVerdict.Limited)]
    [InlineData(400, false, KeyVerdict.Invalid)]
    [InlineData(400, true, KeyVerdict.NotVerified)]
    [InlineData(404, true, KeyVerdict.NotVerified)]
    [InlineData(500, false, KeyVerdict.Unreachable)]
    [InlineData(null, false, KeyVerdict.Unreachable)]
    [InlineData(null, true, KeyVerdict.NotVerified)]
    public void Statuses_become_verdicts(int? status, bool custom, KeyVerdict verdict) =>
        Assert.Equal(verdict, KeyChecker.Verdict(status, custom).Verdict);

    [Fact]
    public async Task A_refused_key_is_invalid_and_the_key_is_in_no_message()
    {
        var net = new StubHandler(HttpStatusCode.Unauthorized);
        using var checker = new KeyChecker(net, _ => null);
        var result = await checker.CheckAtAsync("anthropic", Key, null, TestContext.Current.CancellationToken);
        Assert.Equal(KeyVerdict.Invalid, result.Verdict);
        Assert.False(result.Saves);
        Assert.DoesNotContain(Key, result.Message, StringComparison.Ordinal);
        var request = Assert.Single(net.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.anthropic.com/v1/models", request.Url);
        Assert.Equal(Key, request.Headers["x-api-key"]);
    }

    [Fact]
    public async Task The_base_url_from_settings_is_where_the_key_goes()
    {
        var net = new StubHandler(HttpStatusCode.OK);
        using var checker = new KeyChecker(net, _ => null);
        var s = new AppSettings { BaseUrls = { ["openrouter"] = "https://proxy.example.com/api/v1" } };
        var result = await checker.CheckAsync("openrouter", Key, s, TestContext.Current.CancellationToken);
        Assert.Equal(KeyVerdict.Verified, result.Verdict);
        Assert.True(result.Saves);
        Assert.Equal("https://proxy.example.com/api/v1/key", Assert.Single(net.Requests).Url);
    }

    [Fact]
    public async Task A_cleartext_gateway_never_gets_the_key_unless_allowed()
    {
        var net = new StubHandler(HttpStatusCode.OK);
        var s = new AppSettings { BaseUrls = { ["openai"] = "http://gateway.example.com/v1" } };
        using (var checker = new KeyChecker(net, _ => null))
        {
            var result = await checker.CheckAsync("openai", Key, s, TestContext.Current.CancellationToken);
            Assert.Equal(KeyVerdict.NotVerified, result.Verdict);
            Assert.True(result.Saves);
            Assert.Empty(net.Requests);
        }
        using (var allowed = new KeyChecker(net, _ => null))
        {
            s.AllowCleartextHttp = true;
            Assert.Equal(KeyVerdict.Verified, (await allowed.CheckAsync("openai", Key, s, TestContext.Current.CancellationToken)).Verdict);
            Assert.Single(net.Requests);
        }
        // Settings decide, not the app's own environment (the brain it starts gets Settings' answer).
        using (var envOnly = new KeyChecker(net, name => name == KeyChecker.AllowCleartextEnv ? "1" : null))
        {
            s.AllowCleartextHttp = false;
            Assert.Equal(KeyVerdict.NotVerified, (await envOnly.CheckAsync("openai", Key, s, TestContext.Current.CancellationToken)).Verdict);
            Assert.Single(net.Requests);
        }
    }

    [Fact]
    public void The_base_url_falls_back_to_the_brain_variable()
    {
        using var checker = new KeyChecker(new StubHandler(HttpStatusCode.OK),
            name => name == "FREEFALL_OPENAI_COMPATIBLE_BASE_URL" ? " https://llm.example.com/v1 " : null);
        Assert.Equal("https://llm.example.com/v1", checker.BaseUrlFor("openai-compatible", new AppSettings()));
        Assert.Equal("https://set.example.com", checker.BaseUrlFor("openai-compatible",
            new AppSettings { BaseUrls = { ["openai-compatible"] = "https://set.example.com" } }));
        Assert.Null(checker.BaseUrlFor("openai", null));
    }

    [Fact]
    public async Task No_connection_is_unreachable_with_a_plain_reason()
    {
        var net = new StubHandler(new HttpRequestException(HttpRequestError.NameResolutionError, $"No such host: {Key}"));
        using var checker = new KeyChecker(net, _ => null);
        var result = await checker.CheckAtAsync("openai", Key, null, TestContext.Current.CancellationToken);
        Assert.Equal(KeyVerdict.Unreachable, result.Verdict);
        Assert.Contains("not found", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, result.Message, StringComparison.Ordinal);

        // A gateway that cannot be reached saves the key as not verified.
        var custom = await checker.CheckAtAsync("openai", Key, "https://gw.example.com/v1", TestContext.Current.CancellationToken);
        Assert.Equal(KeyVerdict.NotVerified, custom.Verdict);
    }

    [Fact]
    public async Task A_slow_server_times_out_but_a_cancel_is_a_cancel()
    {
        var net = new StubHandler(HttpStatusCode.OK) { Hang = true };
        using var checker = new KeyChecker(net, _ => null, TimeSpan.FromMilliseconds(100));
        var result = await checker.CheckAtAsync("deepseek", Key, null, TestContext.Current.CancellationToken);
        Assert.Equal(KeyVerdict.Unreachable, result.Verdict);
        Assert.Contains("no answer within", result.Message, StringComparison.Ordinal);

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAtAsync("deepseek", Key, null, cancel.Token));
    }

    [Fact]
    public async Task A_provider_without_a_check_sends_nothing()
    {
        var net = new StubHandler(HttpStatusCode.OK);
        using var checker = new KeyChecker(net, _ => null);
        Assert.Equal(KeyVerdict.NoCheck, (await checker.CheckAtAsync("chatgpt", Key, null, TestContext.Current.CancellationToken)).Verdict);
        Assert.Equal(KeyVerdict.NoCheck, (await checker.CheckAtAsync("openai", "", null, TestContext.Current.CancellationToken)).Verdict);
        Assert.Empty(net.Requests);
    }
}

file sealed record SeenRequest(HttpMethod Method, string Url, IReadOnlyDictionary<string, string> Headers);

file sealed class StubHandler : HttpMessageHandler
{
    readonly HttpStatusCode _status;
    readonly Exception? _error;

    public StubHandler(HttpStatusCode status) => _status = status;

    public StubHandler(Exception error) => _error = error;

    public bool Hang { get; init; }

    public List<SeenRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new SeenRequest(
            request.Method,
            request.RequestUri!.ToString(),
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (_error is not null)
        {
            throw _error;
        }
        return new HttpResponseMessage(_status);
    }
}
