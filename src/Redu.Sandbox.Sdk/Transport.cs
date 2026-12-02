using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

/// <summary>One answer of redu: its status, its body as it came, and the headers this client reads.</summary>
internal sealed class Answer
{
    public int Status { get; init; }
    public byte[] Body { get; init; } = Array.Empty<byte>();
    public string? ContentType { get; init; }
    public string? ContentRange { get; init; }
    public string? RetryAfter { get; init; }
}

/// <summary>
/// What a request sends: JSON, or a file's bytes as they are (application/octet-stream). A null payload sends no
/// body. RawAnswer hands a 2xx answer's bytes back as they are, instead of checking that they are JSON.
/// </summary>
internal sealed class Payload
{
    public byte[]? Data { get; init; }
    public string? ContentType { get; init; }
    public bool RawAnswer { get; init; }

    /// <summary>A JSON answer the caller reads itself, from its text (the audit log): asked for as JSON, not checked here.</summary>
    public bool JsonText { get; init; }

    public static readonly Payload None = new();

    public static readonly Payload Text = new() { JsonText = true };

    /// <summary>
    /// A request body is JSON for redu, never HTML: '+', '&lt;' and non-ASCII text are sent as they are, not as \u escapes.
    /// </summary>
    private static readonly JsonWriterOptions BodyWriter = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Payload Of(JsonNode? body)
    {
        if (body is null)
        {
            return None;
        }
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, BodyWriter))
        {
            body.WriteTo(w);
        }
        return new Payload { Data = ms.ToArray(), ContentType = "application/json" };
    }
}

/// <summary>JSON helpers: every answer is checked for its shape before it is read.</summary>
internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    public static bool IsBlank(byte[] body)
    {
        foreach (byte b in body)
        {
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsValid(byte[] body)
    {
        try
        {
            using JsonDocument _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The answer as a JSON object, or null when it is not one.</summary>
    public static JsonElement? ObjectOf(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The value decoded, or null when it does not fit the type.</summary>
    public static T? Decode<T>(JsonElement e) where T : class
    {
        try
        {
            return e.Deserialize<T>(Options);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public static bool TryString(JsonElement obj, string name, out string value)
    {
        value = "";
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String)
        {
            value = v.GetString() ?? "";
            return true;
        }
        return false;
    }

    /// <summary>Whether the object has this field as a non-empty string.</summary>
    public static bool HasString(JsonElement obj, string name) => TryString(obj, name, out string s) && s.Length > 0;

    public static bool Has(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out _);

    /// <summary>The field, when it is present and not null.</summary>
    public static bool TryField(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }
}

/// <summary>Sends requests and turns answers into values or <see cref="ReduException"/>.</summary>
internal sealed class Transport
{
    /// <summary>The longest Retry-After the client waits out by itself; a longer one is returned.</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>Bounds what the client reads of one answer.</summary>
    private const int MaxBody = 32 << 20;

    private readonly HttpClient _http;
    private readonly string? _apiKey;
    private readonly Func<CancellationToken, ValueTask<string>>? _tokenSource;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxRateLimitRetries;
    private readonly string _userAgent;

    public Transport(HttpClient http, string baseUrl, string? apiKey, Func<CancellationToken, ValueTask<string>>? tokenSource,
        TimeSpan requestTimeout, TimeSpan pollInterval, int maxRateLimitRetries, string userAgent)
    {
        _http = http;
        BaseUrl = baseUrl;
        _apiKey = apiKey;
        _tokenSource = tokenSource;
        _requestTimeout = requestTimeout;
        PollInterval = pollInterval;
        _maxRateLimitRetries = maxRateLimitRetries;
        _userAgent = userAgent;
    }

    public string BaseUrl { get; }

    public TimeSpan PollInterval { get; }

    private async ValueTask<string> AuthHeaderAsync(CancellationToken ct)
    {
        if (_apiKey is not null)
        {
            // The API reads an API key from "Authorization: Bearer <64 hex>" (and from x-api-key).
            return "Bearer " + _apiKey;
        }
        string token;
        try
        {
            token = await _tokenSource!(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("redu: the token source failed: " + ex.Message, ex);
        }
        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException("redu: the token source returned no token");
        }
        return "Bearer " + token;
    }

    /// <summary>One HTTP exchange: the 2xx answer, or a <see cref="ReduException"/> (Status 0 when no answer came back).</summary>
    public async Task<Answer> OnceAsync(string method, string path, Payload p, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            throw CanceledError(new OperationCanceledException(ct), method, path);
        }
        string auth;
        try
        {
            auth = await AuthHeaderAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            throw CanceledError(oce, method, path);
        }

        using var rcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_requestTimeout > TimeSpan.Zero)
        {
            rcts.CancelAfter(_requestTimeout);
        }
        using var req = new HttpRequestMessage(new HttpMethod(method), BaseUrl + path);
        if (p.ContentType is not null)
        {
            req.Content = new ByteArrayContent(p.Data ?? Array.Empty<byte>());
            req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(p.ContentType);
        }
        req.Headers.TryAddWithoutValidation("Accept", p.RawAnswer ? "application/octet-stream, application/json" : "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        req.Headers.TryAddWithoutValidation("Authorization", auth);
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> h in headers)
            {
                req.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
        }

        int status;
        byte[] data;
        string? contentType = null, contentRange = null, retryAfter = null;
        try
        {
            using HttpResponseMessage res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, rcts.Token).ConfigureAwait(false);
            status = (int)res.StatusCode;
            if (res.Headers.TryGetValues("Retry-After", out IEnumerable<string>? ra))
            {
                retryAfter = string.Join(",", ra);
            }
            if (res.Content.Headers.TryGetValues("Content-Type", out IEnumerable<string>? ctv))
            {
                contentType = string.Join(",", ctv);
            }
            if (res.Content.Headers.TryGetValues("Content-Range", out IEnumerable<string>? cr))
            {
                contentRange = string.Join(",", cr);
            }
            data = await ReadLimitedAsync(res.Content, rcts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            if (ct.IsCancellationRequested)
            {
                throw CanceledError(ex, method, path);
            }
            string msg = "The connection to redu failed before an answer came back.";
            if (rcts.IsCancellationRequested)
            {
                msg = $"No answer from redu within {Format(_requestTimeout)}.";
            }
            throw new ReduException(0, ReduErrorCodes.NetworkError, msg, ex) { Method = method, Path = path };
        }

        var answer = new Answer { Status = status, Body = data, ContentType = contentType, ContentRange = contentRange, RetryAfter = retryAfter };
        if (status >= 400)
        {
            throw ErrorFromAnswer(answer, method, path);
        }
        if (!p.RawAnswer && !p.JsonText && !Json.IsBlank(data) && !Json.IsValid(data))
        {
            throw new ReduException(status, ReduErrorCodes.UnexpectedAnswer,
                $"redu answered HTTP {status} with a body that is not JSON.") { Method = method, Path = path };
        }
        return answer;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, CancellationToken ct)
    {
        using Stream s = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[81920];
        while (ms.Length < MaxBody)
        {
            int want = (int)Math.Min(buf.Length, MaxBody - ms.Length);
            int n = await s.ReadAsync(buf.AsMemory(0, want), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>A request with a JSON body (or none).</summary>
    public Task<Answer> RequestAsync(string method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers, CancellationToken ct) =>
        SendAsync(method, path, Payload.Of(body), headers, ct);

    /// <summary>
    /// <see cref="OnceAsync"/>, sent again after a 429 rate_limited for up to MaxRateLimitRetries times. redu's rate
    /// Limits answer before any route runs (the API mounts them ahead of the routes), so nothing was done and the same
    /// request, with the same Idempotency-Key, is safe to send again. A 429 with any other code (sandbox_busy is the
    /// sandbox service's) is not a rate limit and is thrown.
    /// </summary>
    public async Task<Answer> SendAsync(string method, string path, Payload p, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await OnceAsync(method, path, p, headers, ct).ConfigureAwait(false);
            }
            catch (ReduException e) when (e.Status == 429 && e.Code == "rate_limited" && attempt < _maxRateLimitRetries)
            {
                TimeSpan wait = e.RetryAfter ?? PollInterval;
                if (wait > MaxRetryAfter)
                {
                    throw;
                }
                await SleepAsync(wait, method, path, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Waits, or throws the canceled error when the token ends first.</summary>
    public static async Task SleepAsync(TimeSpan d, string method, string path, CancellationToken ct)
    {
        try
        {
            if (d > TimeSpan.Zero)
            {
                await Task.Delay(d, ct).ConfigureAwait(false);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException oce)
        {
            throw CanceledError(oce, method, path);
        }
    }

    public static ReduException CanceledError(Exception? cause, string method, string path) =>
        new(0, ReduErrorCodes.Canceled, "The call's cancellation token ended before the call finished.",
            cause as OperationCanceledException ?? new OperationCanceledException("canceled", cause))
        {
            Method = method,
            Path = path,
        };

    public static ReduException Unexpected(Answer a, string method, string path, string what)
    {
        var e = new ReduException(a.Status, ReduErrorCodes.UnexpectedAnswer,
            $"redu answered HTTP {a.Status} to {what} with a body this client does not recognise.")
        {
            Method = method,
            Path = path,
        };
        if (!Json.IsBlank(a.Body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(a.Body);
                e.Details = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }
        return e;
    }

    /// <summary>The error of an answer that may carry a terminal's password: never with its body.</summary>
    public static ReduException NoSecret(Answer a, string method, string path, string what) =>
        new(a.Status, ReduErrorCodes.UnexpectedAnswer,
            $"redu answered HTTP {a.Status} to {what} with a body this client does not recognise.")
        {
            Method = method,
            Path = path,
        };

    /// <summary>Retry-After: seconds (redu's limiters send seconds), or an HTTP date.</summary>
    internal static TimeSpan? RetryAfterOf(string? v)
    {
        v = v?.Trim();
        if (string.IsNullOrEmpty(v))
        {
            return null;
        }
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n >= 0 && !double.IsInfinity(n))
        {
            return TimeSpan.FromSeconds(n);
        }
        if (DateTimeOffset.TryParseExact(v, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at))
        {
            TimeSpan d = at - DateTimeOffset.UtcNow;
            if (d < TimeSpan.Zero)
            {
                d = TimeSpan.Zero;
            }
            return TimeSpan.FromSeconds(Math.Round(d.TotalSeconds));
        }
        return null;
    }

    /// <summary>
    /// The error of a non-2xx answer. redu's envelope is read as it is; an "error" that is a bare string gets its code
    /// from the status; an answer that is not JSON (the auth layer's plain-text 403, a proxy's page) gets its code from
    /// the status and a sentence of ours, with a short plain text kept as the message.
    /// </summary>
    internal static ReduException ErrorFromAnswer(Answer a, string method, string path)
    {
        int status = a.Status;
        TimeSpan? retryAfter = RetryAfterOf(a.RetryAfter);
        JsonElement? outer = Json.ObjectOf(a.Body);
        if (outer is JsonElement o && o.TryGetProperty("error", out JsonElement err))
        {
            if (err.ValueKind == JsonValueKind.String)
            {
                return new ReduException(status, ReduErrorCodes.ForStatus(status), err.GetString() ?? "")
                {
                    Method = method,
                    Path = path,
                    RetryAfter = retryAfter,
                };
            }
            if (err.ValueKind == JsonValueKind.Object)
            {
                string code = Json.TryString(err, "code", out string c) && c.Length > 0 ? c : ReduErrorCodes.ForStatus(status);
                string message = Json.TryString(err, "message", out string m) ? m : $"redu answered HTTP {status}.";
                var e = new ReduException(status, code, message)
                {
                    Method = method,
                    Path = path,
                    RetryAfter = retryAfter,
                    Hint = Json.TryString(err, "hint", out string h) ? h : null,
                };
                if (err.TryGetProperty("details", out JsonElement d))
                {
                    e.Details = d.Clone();
                }
                else
                {
                    var rest = new JsonObject();
                    foreach (JsonProperty prop in err.EnumerateObject())
                    {
                        if (prop.Name != "code" && prop.Name != "message" && prop.Name != "hint")
                        {
                            rest[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                        }
                    }
                    if (rest.Count > 0)
                    {
                        using JsonDocument doc = JsonDocument.Parse(rest.ToJsonString());
                        e.Details = doc.RootElement.Clone();
                    }
                }
                return e;
            }
        }
        string text = Encoding.UTF8.GetString(a.Body).Trim();
        string ct = (a.ContentType ?? "").ToLowerInvariant();
        string msg;
        if (!Json.IsValid(a.Body) && ct.StartsWith("text/plain", StringComparison.Ordinal) && a.Body.Length > 0 && a.Body.Length <= 200 && text.Length > 0)
        {
            msg = text;
        }
        else
        {
            msg = $"redu answered HTTP {status} without its own error body (for example a proxy's error page).";
        }
        return new ReduException(status, ReduErrorCodes.ForStatus(status), msg)
        {
            Method = method,
            Path = path,
            RetryAfter = retryAfter,
        };
    }

    internal static string Format(TimeSpan d)
    {
        if (d.TotalSeconds >= 1 && d.Milliseconds == 0)
        {
            return d.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s";
        }
        return d.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) + " ms";
    }
}
