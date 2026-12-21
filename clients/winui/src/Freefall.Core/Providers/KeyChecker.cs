using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Freefall.Core.Settings;

namespace Freefall.Core.Providers;

/// <summary>How a key check went.</summary>
public enum KeyVerdict
{
    /// <summary>The company (or the gateway) accepted the key.</summary>
    Verified,
    /// <summary>The company accepted the key but is limiting it (quota or rate).</summary>
    Limited,
    /// <summary>The company refused the key (401 or 403).</summary>
    Invalid,
    /// <summary>No answer to trust (offline, a server error): the user decides.</summary>
    Unreachable,
    /// <summary>Saved without a check: a custom base URL that was not checked, or one that gave no usable answer.</summary>
    NotVerified,
    /// <summary>Nothing to check: no key, or a provider without a key check.</summary>
    NoCheck,
}

/// <summary>A key check's verdict, and for <see cref="KeyVerdict.Unreachable"/> why, in plain
/// words. Never holds the key.</summary>
public sealed record KeyCheckResult(KeyVerdict Verdict, string? Reason = null)
{
    /// <summary>Whether to save the key without asking again.</summary>
    public bool Saves => Verdict is KeyVerdict.Verified or KeyVerdict.Limited or KeyVerdict.NotVerified;

    public string Message => Verdict switch
    {
        KeyVerdict.Verified => "Key checked and saved in Windows Credential Manager.",
        KeyVerdict.Limited => "Key accepted and saved, but the company says it is over its limit or out of credit.",
        KeyVerdict.Invalid => "The company refused this key. Check it and paste it again.",
        KeyVerdict.Unreachable => $"Could not check the key ({Reason ?? "no connection?"}). Save it anyway, or try again.",
        KeyVerdict.NotVerified => "Saved in Windows Credential Manager, not verified: your custom base URL could not confirm the key.",
        _ => "This provider has no key to check.",
    };
}

/// <summary>What a check does for a provider and base URL.</summary>
public abstract record KeyCheckPlan
{
    private KeyCheckPlan()
    {
    }

    /// <summary>Send one GET (to the company, or to an allowed custom base URL).</summary>
    public sealed record Send(Uri Url, IReadOnlyDictionary<string, string> Headers, bool Custom) : KeyCheckPlan
    {
        /// <summary>The header names only (the values hold the key).</summary>
        public override string ToString() => $"GET {Url} ({string.Join(", ", Headers.Keys)}){(Custom ? " custom" : "")}";
    }

    /// <summary>Save without sending the key anywhere: a custom base URL the brain would refuse.</summary>
    public sealed record SaveUnchecked : KeyCheckPlan;

    /// <summary>Nothing to check.</summary>
    public sealed record None : KeyCheckPlan;
}

/// <summary>
/// Checks a pasted API key before it is saved (the Mac app's <c>KeyCheck</c>):
/// one free request that lists models or describes the key, no prompt,
/// nothing billed. The request goes where the brain will send the key: the
/// company's own API (src/freefall/config.py <c>DEFAULT_BASE_URLS</c>), or the
/// base URL the user set for it. A base URL the brain itself would refuse
/// (<c>check_base_url</c>) never gets the key: the key is then saved unchecked
/// and shown as not verified, so a gateway user can always finish setup.
/// Redirects are not followed, so the key goes to that one address only.
/// </summary>
public sealed class KeyChecker : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public const string AllowCleartextEnv = "FREEFALL_ALLOW_CLEARTEXT_BASE_URL";

    readonly HttpClient _http;
    readonly Func<string, string?> _env;
    readonly TimeSpan _timeout;

    /// <param name="handler">The network (a stub in tests); null: a handler that follows no redirect.</param>
    /// <param name="env">Environment lookup (tests); null: the app's environment.</param>
    /// <param name="timeout">How long a check waits; default <see cref="Timeout"/>.</param>
    public KeyChecker(HttpMessageHandler? handler = null, Func<string, string?>? env = null, TimeSpan? timeout = null)
    {
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        _env = env ?? Environment.GetEnvironmentVariable;
        _timeout = timeout ?? Timeout;
    }

    sealed record Route(string Vendor, string Base, string Path, Func<string, IReadOnlyDictionary<string, string>> Headers, bool AlwaysCustom = false);

    static Route? RouteFor(string vendor)
    {
        static IReadOnlyDictionary<string, string> Bearer(string k) => new Dictionary<string, string> { ["Authorization"] = "Bearer " + k };
        return vendor.Trim().ToLowerInvariant() switch
        {
            "openai" => new("openai", "https://api.openai.com/v1", "/models", Bearer),
            "anthropic" => new("anthropic", "https://api.anthropic.com/v1", "/models",
                k => new Dictionary<string, string> { ["x-api-key"] = k, ["anthropic-version"] = "2023-06-01" }),
            "gemini" => new("gemini", "https://generativelanguage.googleapis.com/v1beta", "/models",
                k => new Dictionary<string, string> { ["x-goog-api-key"] = k }),
            "openrouter" => new("openrouter", "https://openrouter.ai/api/v1", "/key", Bearer),
            "deepseek" => new("deepseek", "https://api.deepseek.com", "/models", Bearer),
            // Any OpenAI-compatible server is the user's own endpoint: whatever it answers
            // but a refusal saves the key as not verified.
            "openai-compatible" => new("openai-compatible", "http://localhost:8000/v1", "/models", Bearer, AlwaysCustom: true),
            _ => null,
        };
    }

    /// <summary>Whether a check exists for this vendor (<c>openai</c>, <c>anthropic</c> ...).</summary>
    public static bool HasCheck(string vendor) => RouteFor(vendor) is not null;

    /// <summary>
    /// Would the brain send keys to this base URL? The same rule as <c>check_base_url</c>
    /// in src/freefall/config.py: http or https with a host, no credentials in the URL,
    /// and cleartext http only to this PC (or with FREEFALL_ALLOW_CLEARTEXT_BASE_URL=1).
    /// </summary>
    public static bool BrainAllows(string baseUrl, bool allowCleartext = false)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || Authority(baseUrl.Trim()).Contains('@', StringComparison.Ordinal))
        {
            return false;
        }
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
        {
            return false;
        }
        return uri.Scheme switch
        {
            "https" => true,
            "http" => allowCleartext || IsLoopback(uri.Host),
            _ => false,
        };
    }

    /// <summary>The part between <c>://</c> and the path.</summary>
    static string Authority(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }
        start += 3;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? url[start..] : url[start..end];
    }

    /// <summary>localhost or a loopback address (<c>_is_loopback</c> in config.py); any other name may resolve off this PC.</summary>
    public static bool IsLoopback(string host)
    {
        var name = host.Trim('[', ']').ToLowerInvariant().TrimEnd('.');
        if (name == "localhost")
        {
            return true;
        }
        if (!IPAddress.TryParse(name, out var ip))
        {
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        return IPAddress.IsLoopback(ip);
    }

    /// <param name="vendor">The brain's vendor (<see cref="Provider.Vendor"/>).</param>
    /// <param name="baseUrl">The custom base URL the brain will use for it; null or empty for the company's own API.</param>
    public static KeyCheckPlan Plan(string vendor, string key, string? baseUrl = null, bool allowCleartext = false)
    {
        var k = (key ?? "").Trim();
        if (k.Length == 0 || RouteFor(vendor ?? "") is not { } r)
        {
            return new KeyCheckPlan.None();
        }
        var custom = (baseUrl ?? "").Trim().Trim('/');
        var isCustom = r.AlwaysCustom || (custom.Length > 0 && custom != r.Base);
        var target = custom.Length > 0 ? custom : r.Base;
        if (isCustom && !BrainAllows(target, allowCleartext))
        {
            return new KeyCheckPlan.SaveUnchecked();
        }
        if (!Uri.TryCreate(target + r.Path, UriKind.Absolute, out var url))
        {
            return new KeyCheckPlan.SaveUnchecked();
        }
        return new KeyCheckPlan.Send(url, r.Headers(k), isCustom);
    }

    /// <summary>The HTTP status of the check -> a verdict; null: no response at all. A custom base
    /// URL that gives no usable answer saves the key as not verified; a refusal is still a refusal.</summary>
    public static KeyCheckResult Verdict(int? status, bool custom = false, string? reason = null)
    {
        if (status is not { } s)
        {
            return custom ? new(KeyVerdict.NotVerified) : new(KeyVerdict.Unreachable, reason ?? "no connection?");
        }
        return s switch
        {
            >= 200 and < 300 => new(KeyVerdict.Verified),
            401 or 403 => new(KeyVerdict.Invalid),
            402 or 429 => new(KeyVerdict.Limited),
            400 when !custom => new(KeyVerdict.Invalid), // Gemini answers 400 API_KEY_INVALID
            _ => custom ? new(KeyVerdict.NotVerified) : new(KeyVerdict.Unreachable, $"the company answered {s}"),
        };
    }

    /// <summary>The base URL the brain the app starts will use for <paramref name="vendor"/>:
    /// Settings > Models first (the app passes it as FREEFALL_&lt;VENDOR&gt;_BASE_URL), else that
    /// variable in the app's own environment. Null: the company's own API.</summary>
    public string? BaseUrlFor(string vendor, AppSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(vendor);
        if (settings?.BaseUrls.FirstOrDefault(kv => string.Equals(kv.Key, vendor, StringComparison.OrdinalIgnoreCase)).Value is { } set &&
            !string.IsNullOrWhiteSpace(set))
        {
            return set.Trim();
        }
        var env = _env($"FREEFALL_{vendor.ToUpperInvariant().Replace('-', '_')}_BASE_URL");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    /// <summary>Checks <paramref name="key"/> for <paramref name="vendor"/> where the brain will send it
    /// (and, as that brain, over cleartext http to another computer only when Settings allows it).</summary>
    public Task<KeyCheckResult> CheckAsync(string vendor, string key, AppSettings? settings, CancellationToken ct) =>
        CheckCoreAsync(vendor, key, BaseUrlFor(vendor, settings), settings?.AllowCleartextHttp ?? _env(AllowCleartextEnv) == "1", ct);

    /// <summary>Checks <paramref name="key"/> against <paramref name="baseUrl"/> (null: the company's own API).</summary>
    public Task<KeyCheckResult> CheckAtAsync(string vendor, string key, string? baseUrl, CancellationToken ct) =>
        CheckCoreAsync(vendor, key, baseUrl, _env(AllowCleartextEnv) == "1", ct);

    async Task<KeyCheckResult> CheckCoreAsync(string vendor, string key, string? baseUrl, bool allowCleartext, CancellationToken ct)
    {
        var plan = Plan(vendor, key, baseUrl, allowCleartext);
        switch (plan)
        {
            case KeyCheckPlan.SaveUnchecked:
                return new(KeyVerdict.NotVerified);
            case KeyCheckPlan.Send send:
                var (status, reason) = await SendAsync(send, ct).ConfigureAwait(false);
                return Verdict(status, send.Custom, reason);
            default:
                return new(KeyVerdict.NoCheck);
        }
    }

    async Task<(int? Status, string? Reason)> SendAsync(KeyCheckPlan.Send send, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, send.Url);
        foreach (var (name, value) in send.Headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return ((int)response.StatusCode, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"no answer within {Math.Max(1, (int)Math.Round(_timeout.TotalSeconds))} s");
        }
        catch (HttpRequestException e)
        {
            // Our own words: an exception's text may echo the address.
            return (null, e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "the address was not found; no connection?",
                HttpRequestError.ConnectionError => "could not connect; no connection?",
                HttpRequestError.SecureConnectionError => "the secure connection failed",
                HttpRequestError.ProxyTunnelError => "the proxy refused the connection",
                _ => "no usable answer",
            });
        }
    }

    public void Dispose() => _http.Dispose();
}
