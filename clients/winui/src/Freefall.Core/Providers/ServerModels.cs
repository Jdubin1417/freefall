using System.Net.Http.Headers;
using System.Text.Json;
using Freefall.Core.Settings;

namespace Freefall.Core.Providers;

/// <summary>A model a server lists. <see cref="Vision"/>: whether it reads images, when the server says.</summary>
public sealed record ServerModel(string Id, string? Name, bool? Vision)
{
    /// <summary>"claude-haiku-5.5 (Claude Haiku 5.5)", and a note when it cannot see the screen.</summary>
    public string Label
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(Name) || string.Equals(Name, Id, StringComparison.OrdinalIgnoreCase) ? "" : $" ({Name.Trim()})";
            return Id + name + (Vision == false ? " · can't see the screen" : "");
        }
    }
}

/// <summary>What listing a server's models came to: the models, or why there are none.</summary>
public sealed record ServerModelList(IReadOnlyList<ServerModel> Models, string? Problem)
{
    public static ServerModelList Failed(string problem) => new([], problem);
}

/// <summary>
/// Lists the models a self-hosted or OpenAI-compatible server offers (<c>GET {base}/models</c>,
/// the OpenAI format Ollama, LM Studio, vLLM and most gateways speak), so the user picks one
/// it really serves instead of typing a name. The same address rules as the brain: a base URL
/// the brain would refuse is never asked, and the key (when one is saved) goes only to the
/// address the brain will use. Redirects are not followed.
/// </summary>
public sealed class ServerModels : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    const int MaxBytes = 4 * 1024 * 1024;

    readonly HttpClient _http;
    readonly TimeSpan _timeout;

    /// <param name="handler">The network (a stub in tests); null: a handler that follows no redirect.</param>
    public ServerModels(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        _timeout = timeout ?? Timeout;
    }

    /// <summary>Whether Freefall can list models for this provider (a server the user runs).</summary>
    public static bool Lists(Provider p) => p.SelfHosted;

    /// <summary>The address the brain uses for a self-hosted provider: Settings > Models, else
    /// the server's usual local address (src/freefall/config.py <c>DEFAULT_BASE_URLS</c>).
    /// Null for OpenAI-compatible without an address: there is no usual one to guess.</summary>
    public static string? BaseFor(AppSettings s, Provider p)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(p);
        if (s.BaseUrls.FirstOrDefault(kv => string.Equals(kv.Key, p.Vendor, StringComparison.OrdinalIgnoreCase)).Value is { } set &&
            !string.IsNullOrWhiteSpace(set))
        {
            return set.Trim();
        }
        return p.Vendor switch
        {
            "ollama" => "http://localhost:11434/v1",
            "lmstudio" => "http://localhost:1234/v1",
            _ => null,
        };
    }

    /// <summary>Asks <paramref name="baseUrl"/> for its models, with <paramref name="key"/> as a bearer token when given.</summary>
    public async Task<ServerModelList> ListAsync(string? baseUrl, string? key, bool allowCleartext, CancellationToken ct)
    {
        var root = (baseUrl ?? "").Trim().TrimEnd('/');
        if (root.Length == 0)
        {
            return ServerModelList.Failed("Set the server's address first.");
        }
        if (!KeyChecker.BrainAllows(root, allowCleartext))
        {
            return ServerModelList.Failed(RefusedAddress(root));
        }
        if (!Uri.TryCreate(root + "/models", UriKind.Absolute, out var url))
        {
            return ServerModelList.Failed("That address is not a valid URL.");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(key))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        }
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                return ServerModelList.Failed("The server wants a key: save one under API keys, then load again.");
            }
            if (status is < 200 or >= 300)
            {
                return ServerModelList.Failed($"The server answered {status} instead of a model list.");
            }
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                return ServerModelList.Failed("The server's model list is too large to read.");
            }
            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            var models = Parse(body);
            return models.Count == 0 ? ServerModelList.Failed("The server lists no models.") : new(models, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ServerModelList.Failed($"No answer within {Math.Max(1, (int)Math.Round(_timeout.TotalSeconds))} s. Is the server running?");
        }
        catch (HttpRequestException e)
        {
            // Our own words: an exception's text may echo the address.
            return ServerModelList.Failed(e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "The address was not found.",
                HttpRequestError.ConnectionError => "Could not connect. Is the server running at that address?",
                HttpRequestError.SecureConnectionError => "The secure connection failed.",
                _ => "The server gave no usable answer.",
            });
        }
        catch (JsonException)
        {
            return ServerModelList.Failed("The server's answer is not an OpenAI-style model list.");
        }
    }

    /// <summary>Why the brain would not use this address (the same words as Settings > Models).</summary>
    public static string RefusedAddress(string baseUrl) =>
        Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme == "http" && !KeyChecker.IsLoopback(u.Host)
            ? "Plain http:// to another computer is off. Turn on \"Allow http:// to other computers\", or use https."
            : "The brain refuses this address: use http:// or https:// with no user name or password in it.";

    /// <summary>
    /// The models in an OpenAI-style list (<c>{"data": [{"id": ...}]}</c>, or a bare array).
    /// Ones that say they read images come first, ones that say they cannot come last;
    /// otherwise the server's order. Duplicates and empty ids are dropped.
    /// </summary>
    public static IReadOnlyList<ServerModel> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var items = root.ValueKind switch
        {
            JsonValueKind.Array => root,
            JsonValueKind.Object when root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array => data,
            JsonValueKind.Object when root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array => models,
            _ => throw new JsonException("no model list"),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<ServerModel>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var id = Text(item, "id") ?? Text(item, "model") ?? Text(item, "name");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id.Trim()))
            {
                continue;
            }
            found.Add(new ServerModel(id.Trim(), Text(item, "name"), Vision(item)));
        }
        return [.. found.Select((m, i) => (m, i)).OrderBy(x => x.m.Vision switch { true => 0, null => 1, false => 2 }).ThenBy(x => x.i).Select(x => x.m)];
    }

    static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool? Vision(JsonElement e)
    {
        if (e.TryGetProperty("supports_vision", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return v.GetBoolean();
        }
        // LM Studio and some gateways: "capabilities": ["vision", ...]
        if (e.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
        {
            return caps.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && string.Equals(c.GetString(), "vision", StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
