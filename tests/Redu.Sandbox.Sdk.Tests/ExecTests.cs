using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// The exec rules: one Idempotency-Key per call, sent again unchanged after a lost answer, a 202 or a proxy's page, so
// that a command never runs twice; a new key only after a failure that ran nothing, and only when the key is the
// client's own. The same rules hold for a background command's start.
public class ExecTests
{
    private static readonly Regex ExecPath = new("/exec$");

    private static List<string?> KeysSent(FakeRedu f) => f.Requests("POST", "/exec$").Select(s => s.Header("Idempotency-Key")).ToList();

    [Fact]
    public async Task ACommandRunsOnceAndItsResultIsRead()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(row.Id, new ExecInput
        {
            Argv = new[] { "node", "-e", "console.log(1 + 1)" },
            Env = new Dictionary<string, string> { ["A"] = "1" },
            Cwd = "/root",
            Stdin = "x",
            TimeoutMs = 30000,
        });
        Assert.Equal(0, o.ExitCode);
        Assert.Equal("ran: node -e console.log(1 + 1)\n", o.Stdout);
        Assert.Equal(12.5, o.DurationMs);
        Assert.Equal(1, o.Attempts);
        Assert.StartsWith("sdk-", o.IdempotencyKey);
        Assert.Matches("^sdk-[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", o.IdempotencyKey);
        Assert.Equal(o.IdempotencyKey, KeysSent(f).Single());
        Assert.Equal("{\"argv\":[\"node\",\"-e\",\"console.log(1 + 1)\"],\"env\":{\"A\":\"1\"},\"cwd\":\"/root\",\"stdin\":\"x\",\"timeout_ms\":30000}", f.Last().Text);
        Assert.Equal(1, f.RunsStarted);
    }

    [Fact]
    public async Task ArgvOrCommandExactlyOne()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ExecAsync(id, new ExecInput()));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ExecAsync(id, new ExecInput { Command = "a", Argv = new[] { "b" } }));
        Assert.Empty(f.All());
    }

    [Fact]
    public async Task ASignalledCommandHasNoExitCode()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Result = new JsonObject { ["exit_code"] = null, ["signal"] = 9, ["duration_ms"] = 30000.25, ["stdout_truncated"] = true } } });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "sleep 99" });
        Assert.Null(o.ExitCode);
        Assert.Equal(9, o.Signal);
        Assert.Equal(30000.25, o.DurationMs);
        Assert.True(o.StdoutTruncated);
    }

    [Fact]
    public async Task A202IsAskedAgainUnderTheSameKey()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Pending = true }, new() { Pending = true }, new() { Result = new JsonObject() } });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "make" });
        Assert.Equal(3, o.Attempts);
        List<string?> keys = KeysSent(f);
        Assert.Equal(3, keys.Count);
        Assert.All(keys, k => Assert.Equal(o.IdempotencyKey, k));
        Assert.Equal(1, f.RunsStarted);
    }

    [Fact]
    public async Task ALostAnswerIsAskedAgainUnderTheSameKeyAndNeverRunsTwice()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = ExecPath, DropAfter = true });
        f.Inject(new Injection { Path = ExecPath, ReplaceAfter = Reply.Text(502, "<html>bad gateway</html>", "text/html") });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" });
        Assert.Equal(3, o.Attempts);
        Assert.Equal(1, f.RunsStarted);
        Assert.All(KeysSent(f), k => Assert.Equal(o.IdempotencyKey, k));
    }

    [Fact]
    public async Task A2xxThatIsNotJsonIsTreatedAsALostAnswer()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = ExecPath, ReplaceAfter = Reply.Text(200, "<html>captive portal</html>", "text/html") });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" });
        Assert.Equal(2, o.Attempts);
        Assert.Equal(1, f.RunsStarted);

        f.Inject(new Injection { Path = ExecPath, Respond = Reply.Text(200, "not json", "text/plain"), Times = 10 });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }, new ExecOptions { MaxAttempts = 2 }));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);
    }

    [Fact]
    public async Task OutcomeUnknownIsAskedOnceMore()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = FakeRedu.OutcomeUnknown }, new() { Result = new JsonObject() } });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" });
        Assert.Equal(2, o.Attempts);

        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = FakeRedu.OutcomeUnknown } });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }));
        Assert.Equal("exec_outcome_unknown", e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);
        Assert.Equal(2, f.Requests("POST", "/exec$").Count - 2);
    }

    [Fact]
    public async Task AResultLostRanAndIsNotAskedAgain()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = FakeRedu.ResultLost } });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "rm -rf /tmp/x" }));
        Assert.Equal("exec_result_lost", e.Code);
        Assert.Equal(Ran.Yes, e.Ran);
        Assert.Equal(KeysSent(f).Single(), e.IdempotencyKey);
    }

    [Theory]
    [InlineData("exec_not_started")]
    [InlineData("sandbox_busy")]
    public async Task NothingRanUnderTheClientsKeySoItTriesOnceMoreUnderANewKey(string code)
    {
        using var f = new FakeRedu();
        FakeAnswer a = code == "sandbox_busy" ? FakeRedu.Busy : FakeRedu.NotStarted;
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = a } });
        using ReduClient c = TestClient.Of(f);
        ExecOutcome o = await c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" });
        List<string?> keys = KeysSent(f);
        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
        Assert.Equal(keys[1], o.IdempotencyKey);
        Assert.Equal(2, f.RunsStarted);

        // Twice in a row: thrown, Ran.No.
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = a } });
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = a } });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }));
        Assert.Equal(code, e.Code);
        Assert.Equal(Ran.No, e.Ran);
    }

    [Fact]
    public async Task NothingRanUnderYourKeySoItIsThrownToYou()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Answer = FakeRedu.NotStarted } });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }, new ExecOptions { IdempotencyKey = "mine-1" }));
        Assert.Equal("exec_not_started", e.Code);
        Assert.Equal(Ran.No, e.Ran);
        Assert.Equal("mine-1", e.IdempotencyKey);
        Assert.Equal(FakeRedu.KeyedRanNothingHint, e.Hint);
        Assert.Equal(new[] { "mine-1" }, KeysSent(f));
    }

    [Fact]
    public async Task AKeyReusedForAnotherCommandIsRefused()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        await c.Sandboxes.ExecAsync(id, new ExecInput { Command = "echo one" }, new ExecOptions { IdempotencyKey = "k-1" });
        ExecOutcome again = await c.Sandboxes.ExecAsync(id, new ExecInput { Command = "echo one" }, new ExecOptions { IdempotencyKey = "k-1" });
        Assert.Equal(1, f.RunsStarted);
        Assert.Equal("ran: echo one\n", again.Stdout);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(id, new ExecInput { Command = "echo two" }, new ExecOptions { IdempotencyKey = "k-1" }));
        Assert.Equal("idempotency_key_reused", e.Code);
        Assert.Equal(Ran.No, e.Ran);
    }

    [Fact]
    public async Task ARefusalAfterALostAnswerSaysNothingAboutTheRun()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        // The first answer is lost; then the sandbox is gone (deleted meanwhile): 404 says nothing about the first run.
        f.Inject(new Injection { Path = ExecPath, Drop = true });
        f.Inject(new Injection { Path = ExecPath, Respond = Reply.Json(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "sandbox_not_found", ["message"] = "No such sandbox in your account." } }) });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(row.Id, new ExecInput { Command = "echo hi" }));
        Assert.Equal("sandbox_not_found", e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);

        ReduException first = await TestClient.Fails(() => c.Sandboxes.ExecAsync(Guid.NewGuid().ToString(), new ExecInput { Command = "echo hi" }));
        Assert.Equal(Ran.No, first.Ran);
    }

    [Fact]
    public async Task ARefusalAfterA202SaysNothingAboutTheRun()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        // A 202 means the command may still start: a refusal from before any run says nothing about that one.
        f.Inject(new Injection { Path = ExecPath, Respond = Reply.Json(202, new JsonObject { ["status"] = "pending", ["workflow_id"] = "sandbox-exec-key-x", ["message"] = "No result yet." }) });
        f.Inject(new Injection { Path = ExecPath, Respond = Reply.Json(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "sandbox_not_found", ["message"] = "No such sandbox in your account." } }) });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(row.Id, new ExecInput { Command = "make" }));
        Assert.Equal("sandbox_not_found", e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);
        List<string?> keys = KeysSent(f);
        Assert.Equal(2, keys.Count);
        Assert.All(keys, k => Assert.Equal(e.IdempotencyKey, k));
    }

    [Fact]
    public async Task EveryAttemptPendingIsStillPendingWithTheKeyToRepeat()
    {
        using var f = new FakeRedu();
        f.ExecPlans.Enqueue(new List<ExecStep> { new() { Pending = true } });
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(id, new ExecInput { Command = "make" }, new ExecOptions { MaxAttempts = 3 }));
        Assert.Equal(ReduErrorCodes.StillPending, e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);
        Assert.Contains(e.IdempotencyKey!, e.Hint);
        Assert.Equal(3, KeysSent(f).Count);

        // Repeating it with that key never runs it twice.
        f.ExecPlans.Clear();
        int before = f.RunsStarted;
        ReduException again = await TestClient.Fails(() => c.Sandboxes.ExecAsync(id, new ExecInput { Command = "make" }, new ExecOptions { IdempotencyKey = e.IdempotencyKey, MaxAttempts = 1 }));
        Assert.Equal(ReduErrorCodes.StillPending, again.Code);
        Assert.Equal(before, f.RunsStarted);
    }

    [Fact]
    public async Task ACanceledExecIsUnknownWhileARequestWasInFlight()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = ExecPath, Delay = TimeSpan.FromSeconds(2) });
        using ReduClient c = TestClient.Of(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }, null, cts.Token));
        Assert.Equal(ReduErrorCodes.Canceled, e.Code);
        Assert.Equal(Ran.Unknown, e.Ran);
        Assert.NotNull(e.IdempotencyKey);

        ReduException before = await TestClient.Fails(() => c.Sandboxes.ExecAsync(f.AddSandbox().Id, new ExecInput { Command = "echo hi" }, null, new CancellationToken(true)));
        Assert.Equal(ReduErrorCodes.Canceled, before.Code);
    }

    [Fact]
    public async Task APausedSandboxRefusesAndASuspendedOneIsResumed()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        FakeRedu.Row paused = f.AddSandbox(edit: s => s["status"] = "paused");
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExecAsync(paused.Id, new ExecInput { Command = "echo hi" }));
        Assert.Equal("sandbox_not_running", e.Code);
        Assert.Equal(Ran.No, e.Ran);
        FakeRedu.Row suspended = f.AddSandbox(edit: s => s["status"] = "suspended");
        ExecOutcome o = await c.Sandboxes.ExecAsync(suspended.Id, new ExecInput { Command = "echo hi" });
        Assert.True(o.Resumed);
    }

    [Fact]
    public async Task AStartedCommandFollowsTheSameRules()
    {
        using var f = new FakeRedu();
        f.Inject(new Injection { Path = new Regex("/commands$"), Method = "POST", DropAfter = true });
        f.StartPlans.Enqueue(new List<ExecStep> { new(), new() });
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        StartedCommand s = await c.Sandboxes.StartCommandAsync(id, new CommandInput { Command = "npm run build", Cwd = "/root/app" });
        Assert.Equal(2, s.Attempts);
        Assert.Equal(1, f.CommandsStarted);
        Assert.Equal(CommandStatus.Running, s.Status);
        List<string?> keys = f.Requests("POST", "/commands$").Select(x => x.Header("Idempotency-Key")).ToList();
        Assert.All(keys, k => Assert.Equal(s.IdempotencyKey, k));

        f.StartPlans.Enqueue(new List<ExecStep> { new() { Answer = FakeRedu.NotStarted } });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.StartCommandAsync(id, new CommandInput { Argv = new[] { "sleep", "1" } }, new ExecOptions { IdempotencyKey = "cmd-1" }));
        Assert.Equal(Ran.No, e.Ran);
        Assert.Equal("cmd-1", e.IdempotencyKey);

        f.StartPlans.Enqueue(new List<ExecStep> { new() { Pending = true }, new() });
        StartedCommand p = await c.Sandboxes.StartCommandAsync(id, new CommandInput { Command = "sleep 2" });
        Assert.Equal(2, p.Attempts);
    }
}
