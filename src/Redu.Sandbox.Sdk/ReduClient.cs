using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

/// <summary>
/// How a <see cref="ReduClient"/> is made. Give one credential (<see cref="ApiKey"/>, <see cref="Token"/> or
/// <see cref="TokenSource"/>); with none, the client reads <c>REDU_API_KEY</c> from the environment.
/// </summary>
public sealed class ReduClientOptions
{
    /// <summary>
    /// An API key, sent as <c>Authorization: Bearer &lt;key&gt;</c>. A key reaches sandboxes only when it was granted
    /// <c>sandbox:*</c> or the route's own <c>sandbox:&lt;action&gt;</c>: a full-access <c>*</c> key does not include
    /// them (403 insufficient_scope).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>A signed-in session's access token, sent as <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// A function that hands a fresh session token to each request: a session's access token expires.
    /// </summary>
    public Func<CancellationToken, ValueTask<string>>? TokenSource { get; set; }

    /// <summary>Where the API is. Default: <c>REDU_API_BASE</c> from the environment, else <see cref="ReduClient.DefaultBaseUrl"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The <see cref="System.Net.Http.HttpClient"/> to send requests with. Default: a new one with no timeout of its
    /// own (each request is bounded by <see cref="RequestTimeout"/>). The client does not dispose one you give it.
    /// Its own <see cref="System.Net.Http.HttpClient.Timeout"/> (100 s unless you change it) also cuts requests.
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// How long one HTTP request may take before it is cut. Default 120 s: redu holds a sandbox request up to about
    /// 40 s before it answers 202, and this leaves room for that. <see cref="TimeSpan.Zero"/> means no limit beyond
    /// the call's <see cref="CancellationToken"/>.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = ReduClient.DefaultRequestTimeout;

    /// <summary>How often a request that answered 202 is read again. Default 5 s.</summary>
    public TimeSpan PollInterval { get; set; } = ReduClient.DefaultPollInterval;

    /// <summary>
    /// How many times a request refused by redu's rate limits (429 rate_limited) is sent again after its
    /// Retry-After. Safe for every route: the limits answer before any route runs. Default 2.
    /// </summary>
    public int MaxRateLimitRetries { get; set; } = ReduClient.DefaultMaxRateLimitRetries;

    /// <summary>The User-Agent. Default <c>redu-sandbox-sdk-dotnet/&lt;Version&gt;</c>.</summary>
    public string? UserAgent { get; set; }

    /// <summary>Reads an environment variable. Tests replace it; everyone else leaves it.</summary>
    internal Func<string, string?> GetEnvironmentVariable { get; set; } = Environment.GetEnvironmentVariable;
}

/// <summary>
/// A client for the redu.cloud API. It is safe for concurrent use. Every refusal or failure of a call is a
/// <see cref="ReduException"/>; a wrong argument is an <see cref="ArgumentException"/> before anything is sent.
/// </summary>
public sealed class ReduClient : IDisposable
{
    /// <summary>This client's version, sent in its User-Agent.</summary>
    public const string Version = "0.1.1";

    /// <summary>Where the API is when neither <see cref="ReduClientOptions.BaseUrl"/> nor <c>REDU_API_BASE</c> says otherwise.</summary>
    public const string DefaultBaseUrl = "https://console.redu.cloud";

    /// <summary>The default of <see cref="ReduClientOptions.RequestTimeout"/>: 120 s.</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The default of <see cref="ReduClientOptions.PollInterval"/>: 5 s.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The default of <see cref="ReduClientOptions.MaxRateLimitRetries"/>: 2.</summary>
    public const int DefaultMaxRateLimitRetries = 2;

    private readonly Transport _t;
    private readonly HttpClient? _owned;

    /// <summary>A client with the credential and base URL from the environment (<c>REDU_API_KEY</c>, <c>REDU_API_BASE</c>).</summary>
    public ReduClient() : this(new ReduClientOptions())
    {
    }

    /// <summary>A client with this API key; the base URL is <c>REDU_API_BASE</c>, else <see cref="DefaultBaseUrl"/>.</summary>
    public ReduClient(string apiKey) : this(new ReduClientOptions { ApiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey)) })
    {
    }

    /// <summary>A client made from these options.</summary>
    public ReduClient(ReduClientOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }
        if (options.ApiKey is not null && options.ApiKey.Length == 0)
        {
            throw new ArgumentException("redu: ApiKey needs a non-empty key", nameof(options));
        }
        if (options.Token is not null && options.Token.Length == 0)
        {
            throw new ArgumentException("redu: Token needs a non-empty token", nameof(options));
        }
        int given = (options.ApiKey is not null ? 1 : 0) + (options.Token is not null ? 1 : 0) + (options.TokenSource is not null ? 1 : 0);
        if (given > 1)
        {
            throw new ArgumentException("redu: give an API key or a token, not both", nameof(options));
        }
        if (options.RequestTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: the request timeout cannot be negative");
        }
        if (options.PollInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: the poll interval cannot be negative");
        }
        if (options.MaxRateLimitRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: the rate limit retries cannot be negative");
        }

        string? apiKey = options.ApiKey;
        Func<CancellationToken, ValueTask<string>>? tokenSource = options.TokenSource;
        if (options.Token is not null)
        {
            string token = options.Token;
            tokenSource = _ => new ValueTask<string>(token);
        }
        if (apiKey is null && tokenSource is null)
        {
            string? fromEnv = options.GetEnvironmentVariable("REDU_API_KEY");
            if (string.IsNullOrEmpty(fromEnv))
            {
                throw new ArgumentException("redu: no credential: set ApiKey or Token, or set REDU_API_KEY", nameof(options));
            }
            apiKey = fromEnv;
        }

        string? baseUrl = options.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl))
        {
            baseUrl = options.GetEnvironmentVariable("REDU_API_BASE");
        }
        if (string.IsNullOrEmpty(baseUrl))
        {
            baseUrl = DefaultBaseUrl;
        }
        baseUrl = baseUrl.TrimEnd('/');
        if (!baseUrl.StartsWith("http://", StringComparison.Ordinal) && !baseUrl.StartsWith("https://", StringComparison.Ordinal))
        {
            throw new ArgumentException($"redu: the base URL must start with http:// or https://, got \"{baseUrl}\"", nameof(options));
        }

        HttpClient http;
        if (options.HttpClient is not null)
        {
            http = options.HttpClient;
        }
        else
        {
            _owned = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            http = _owned;
        }

        _t = new Transport(
            http,
            baseUrl,
            apiKey,
            tokenSource,
            options.RequestTimeout,
            options.PollInterval,
            options.MaxRateLimitRetries,
            string.IsNullOrEmpty(options.UserAgent) ? "redu-sandbox-sdk-dotnet/" + Version : options.UserAgent!);
        Sandboxes = new SandboxService(_t);
    }

    /// <summary>Every <c>/v1/sandboxes</c> route.</summary>
    public SandboxService Sandboxes { get; }

    /// <summary>The base URL this client calls, without a trailing slash.</summary>
    public string BaseUrl => _t.BaseUrl;

    /// <summary>
    /// Reads <c>GET /v1/capabilities</c>: what the API offers this caller (its scopes, and whether sandboxes are open to it).
    /// </summary>
    public async Task<JsonElement> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/capabilities";
        Answer a = await _t.RequestAsync("GET", path, null, null, cancellationToken).ConfigureAwait(false);
        JsonElement? obj = Json.ObjectOf(a.Body);
        if (obj is null)
        {
            if (Json.IsBlank(a.Body))
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }
            throw Transport.Unexpected(a, "GET", path, "the capabilities");
        }
        return obj.Value;
    }

    /// <summary>
    /// Whether sandboxes are on for this caller, from the sandboxes block of <c>GET /v1/capabilities</c>. For an API
    /// key it says whether sandboxes are open to the key's account; the key still needs a sandbox scope.
    /// </summary>
    public async Task<bool> SandboxesEnabledAsync(CancellationToken cancellationToken = default)
    {
        JsonElement caps = await GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (caps.TryGetProperty("sandboxes", out JsonElement s) && s.ValueKind == JsonValueKind.Object &&
            s.TryGetProperty("enabled", out JsonElement on) && on.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        return false;
    }

    /// <summary>Disposes the <see cref="HttpClient"/> the client made itself; one you gave it is left alone.</summary>
    public void Dispose()
    {
        _owned?.Dispose();
    }
}
