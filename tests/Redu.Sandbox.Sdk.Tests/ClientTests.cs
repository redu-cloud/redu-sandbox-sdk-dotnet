using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

internal static class TestClient
{
    /// <summary>A client of the fake: short polls so that the tests run fast.</summary>
    public static ReduClient Of(FakeRedu f, string? key = null, Action<ReduClientOptions>? edit = null)
    {
        var o = new ReduClientOptions
        {
            ApiKey = key ?? FakeRedu.Key,
            BaseUrl = f.Url,
            PollInterval = TimeSpan.FromMilliseconds(5),
            RequestTimeout = TimeSpan.FromSeconds(20),
            GetEnvironmentVariable = _ => null,
        };
        edit?.Invoke(o);
        return new ReduClient(o);
    }

    public static Task<ReduException> Fails(Func<Task> call) => Assert.ThrowsAsync<ReduException>(call);
}

public class ClientTests
{
    [Fact]
    public void NeedsACredential()
    {
        var ex = Assert.Throws<ArgumentException>(() => new ReduClient(new ReduClientOptions { GetEnvironmentVariable = _ => null }));
        Assert.Contains("no credential", ex.Message);
    }

    [Fact]
    public void RefusesAKeyAndATokenTogether()
    {
        var ex = Assert.Throws<ArgumentException>(() => new ReduClient(new ReduClientOptions { ApiKey = "k", Token = "t" }));
        Assert.Contains("not both", ex.Message);
        Assert.Throws<ArgumentException>(() => new ReduClient(new ReduClientOptions { ApiKey = "" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReduClient(new ReduClientOptions { ApiKey = "k", PollInterval = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReduClient(new ReduClientOptions { ApiKey = "k", MaxRateLimitRetries = -1 }));
    }

    [Fact]
    public void TimingDefaultsAreTheGoClients()
    {
        // A 202 is read every 5 s, one request may take 120 s, and a 429 rate_limited is sent again twice.
        Assert.Equal(TimeSpan.FromSeconds(5), ReduClient.DefaultPollInterval);
        Assert.Equal(TimeSpan.FromSeconds(120), ReduClient.DefaultRequestTimeout);
        var o = new ReduClientOptions();
        Assert.Equal(TimeSpan.FromSeconds(5), o.PollInterval);
        Assert.Equal(TimeSpan.FromSeconds(120), o.RequestTimeout);
        Assert.Equal(2, o.MaxRateLimitRetries);
        using var c = new ReduClient(new ReduClientOptions { ApiKey = "k", GetEnvironmentVariable = _ => null });
        var t = (Transport)typeof(ReduClient).GetField("_t", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(c)!;
        Assert.Equal(TimeSpan.FromSeconds(5), t.PollInterval);
    }

    [Fact]
    public void ReadsTheEnvironmentAndTheBaseUrl()
    {
        var env = new Dictionary<string, string> { ["REDU_API_KEY"] = "from-env", ["REDU_API_BASE"] = "http://example.test/" };
        using var c = new ReduClient(new ReduClientOptions { GetEnvironmentVariable = k => env.TryGetValue(k, out string? v) ? v : null });
        Assert.Equal("http://example.test", c.BaseUrl);
        using var d = new ReduClient(new ReduClientOptions { ApiKey = "k", GetEnvironmentVariable = _ => null });
        Assert.Equal(ReduClient.DefaultBaseUrl, d.BaseUrl);
        Assert.Throws<ArgumentException>(() => new ReduClient(new ReduClientOptions { ApiKey = "k", BaseUrl = "console.redu.cloud" }));
    }

    [Fact]
    public async Task SendsTheKeyAsABearerAndItsUserAgent()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        await c.Sandboxes.ListAsync();
        Seen s = f.Last();
        Assert.Equal("Bearer " + FakeRedu.Key, s.Header("Authorization"));
        Assert.Equal("redu-sandbox-sdk-dotnet/" + ReduClient.Version, s.Header("User-Agent"));
        Assert.Equal("application/json", s.Header("Accept"));
    }

    [Fact]
    public async Task ATokenSourceIsAskedForEachRequest()
    {
        using var f = new FakeRedu();
        int asked = 0;
        using ReduClient c = TestClient.Of(f, edit: o =>
        {
            o.ApiKey = null;
            o.TokenSource = _ =>
            {
                Interlocked.Increment(ref asked);
                return new ValueTask<string>(FakeRedu.SessionToken);
            };
        });
        await c.Sandboxes.ListAsync();
        await c.Sandboxes.TemplatesAsync();
        Assert.Equal(2, asked);
        Assert.Equal("Bearer " + FakeRedu.SessionToken, f.Last().Header("Authorization"));
    }

    [Fact]
    public async Task ARefusedSessionTokenIsThePlainTextOfTheAuthLayer()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f, edit: o => { o.ApiKey = null; o.Token = "expired"; });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ListAsync());
        Assert.Equal(403, e.Status);
        Assert.Equal("forbidden", e.Code);
        Assert.Equal("Access denied", e.Message);
    }

    [Fact]
    public async Task ABareStringErrorGetsItsCodeFromTheStatus()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f, key: new string('e', 64));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ListAsync());
        Assert.Equal(401, e.Status);
        Assert.Equal("unauthorized", e.Code);
        Assert.Equal("Invalid API Key", e.Message);
    }

    [Fact]
    public async Task AScopeErrorKeepsItsDetails()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f, key: FakeRedu.KeyFullAccess);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ListAsync());
        Assert.Equal("insufficient_scope", e.Code);
        Assert.NotNull(e.Hint);
        Assert.Equal("sandbox:list", e.Details!.Value.GetProperty("required_scope").GetString());
        Assert.Equal("*", e.Details!.Value.GetProperty("granted_scopes")[0].GetString());
        Assert.Equal("GET", e.Method);
        Assert.Equal("/v1/sandboxes", e.Path);
        Assert.Null(e.Ran);
    }

    [Fact]
    public async Task TheEnvelopeIsReadAsItIs()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.GetAsync(Guid.NewGuid().ToString()));
        Assert.Equal(404, e.Status);
        Assert.Equal("sandbox_not_found", e.Code);
        Assert.Equal(FakeRedu.NotFound.Message, e.Message);
        Assert.Equal(FakeRedu.NotFound.Hint, e.Hint);
        Assert.Contains("sandbox_not_found, HTTP 404", e.ToString());
        Assert.Contains(FakeRedu.NotFound.Hint!, e.Describe());

        ReduException v = await TestClient.Fails(() => c.Sandboxes.GetAsync("not-a-uuid"));
        Assert.Equal("validation_error", v.Code);
        Assert.Equal(JsonValueKind.Array, v.Details!.Value.ValueKind);
    }

    [Fact]
    public async Task AnAccountOutsideThePreviewIsTold()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f, key: FakeRedu.KeyNotAdmitted);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.TemplatesAsync());
        Assert.Equal("sandboxes_not_available", e.Code);
        Assert.False(await c.SandboxesEnabledAsync());
        using ReduClient ok = TestClient.Of(f);
        Assert.True(await ok.SandboxesEnabledAsync());
        JsonElement caps = await ok.GetCapabilitiesAsync();
        Assert.Equal("redu.cloud", caps.GetProperty("service").GetString());
    }

    [Fact]
    public async Task AProxyPageGetsItsCodeFromItsStatus()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Method = "POST", Path = new Regex("^/v1/sandboxes$"), Respond = Reply.Text(502, "<html>Bad Gateway</html>", "text/html") });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal(502, e.Status);
        Assert.Equal("bad_gateway", e.Code);
        Assert.Contains("without its own error body", e.Message);
        // A create is never sent twice by the client.
        Assert.Single(f.Requests("POST", "^/v1/sandboxes$"));
    }

    [Fact]
    public async Task ARateLimitIsSentAgainAfterItsRetryAfter()
    {
        using var f = new FakeRedu();
        var limited = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited", ["message"] = "Too many requests." } });
        limited.Headers["Retry-After"] = "0";
        f.Inject(new Injection { Method = "POST", Path = new Regex("^/v1/sandboxes$"), Respond = limited, Times = 2 });
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }, new CreateOptions { IdempotencyKey = "create-1" });
        Assert.Equal("running", sb.Status);
        List<Seen> sent = f.Requests("POST", "^/v1/sandboxes$");
        Assert.Equal(3, sent.Count);
        Assert.All(sent, s => Assert.Equal("create-1", s.Header("Idempotency-Key")));
    }

    [Fact]
    public async Task ARateLimitPastItsRetriesIsThrownWithItsRetryAfter()
    {
        using var f = new FakeRedu();
        var limited = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited", ["message"] = "Too many requests." } });
        limited.Headers["Retry-After"] = "0.01";
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes$"), Respond = limited, Times = 10 });
        using ReduClient c = TestClient.Of(f, edit: o => o.MaxRateLimitRetries = 1);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal("rate_limited", e.Code);
        Assert.Equal(10, e.RetryAfter!.Value.TotalMilliseconds, 3);
        Assert.Equal(2, f.Requests("POST", "^/v1/sandboxes$").Count);

        // A Retry-After longer than a minute is returned at once.
        var slow = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited", ["message"] = "Slow down." } });
        slow.Headers["Retry-After"] = "120";
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/templates$"), Respond = slow });
        ReduException s = await TestClient.Fails(() => c.Sandboxes.TemplatesAsync());
        Assert.Equal(TimeSpan.FromSeconds(120), s.RetryAfter);
    }

    [Fact]
    public void RetryAfterReadsSecondsAndDates()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), Transport.RetryAfterOf("3"));
        Assert.Null(Transport.RetryAfterOf("soon"));
        Assert.Null(Transport.RetryAfterOf(null));
        TimeSpan? d = Transport.RetryAfterOf(DateTimeOffset.UtcNow.AddSeconds(30).ToString("r"));
        Assert.InRange(d!.Value.TotalSeconds, 25, 31);
    }

    [Fact]
    public async Task A2xxThatIsNotJsonIsUnexpected()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/[^/]+$"), Respond = Reply.Text(200, "<html>portal</html>", "text/html") });
        using ReduClient c = TestClient.Of(f);
        FakeRedu.Row row = f.AddSandbox();
        ReduException e = await TestClient.Fails(() => c.Sandboxes.StartDeleteAsync(row.Id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        Assert.Equal(200, e.Status);
    }

    [Fact]
    public async Task ARequestCutAtItsTimeoutIsANetworkError()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes$"), Method = "POST", Delay = TimeSpan.FromSeconds(2) });
        using ReduClient c = TestClient.Of(f, edit: o => o.RequestTimeout = TimeSpan.FromMilliseconds(200));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal(0, e.Status);
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
        Assert.Contains("No answer from redu within 200 ms", e.Message);
    }

    [Fact]
    public async Task ACanceledCallIsCanceled()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes$"), Delay = TimeSpan.FromSeconds(2) });
        using ReduClient c = TestClient.Of(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ListAsync(cts.Token));
        Assert.Equal(ReduErrorCodes.Canceled, e.Code);
        Assert.IsAssignableFrom<OperationCanceledException>(e.InnerException);
    }

    [Fact]
    public async Task AGivenHttpClientIsUsedAndKept()
    {
        using var f = new FakeRedu();
        using var http = new HttpClient();
        using (ReduClient c = TestClient.Of(f, edit: o => o.HttpClient = http))
        {
            await c.Sandboxes.ListAsync();
        }
        // still usable: the client did not dispose it
        using ReduClient d = TestClient.Of(f, edit: o => o.HttpClient = http);
        await d.Sandboxes.ListAsync();
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes$").Count);
    }
}
