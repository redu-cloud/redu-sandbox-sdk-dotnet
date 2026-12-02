using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// Extend, pause, suspend, resume, files and background commands (the API of 20 Nov 2026).
public class FeatureTests
{
    [Fact]
    public async Task ExtendMovesTheEndAndNeverShortensIt()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        ExtendedSandbox x = await c.Sandboxes.ExtendAsync(row.Id, 7200);
        Assert.True(x.Extended);
        Assert.False(x.Capped);
        Assert.NotNull(x.PreviousExpiresAt);
        Assert.NotNull(x.MaxExpiresAt);
        Assert.Equal(row.Id, x.Id);
        Assert.Equal("{\"timeout_s\":7200}", f.Last().Text);
        Assert.Null(f.Last().Header("Idempotency-Key"));

        ExtendedSandbox shorter = await c.Sandboxes.ExtendAsync(row.Id, 60);
        Assert.False(shorter.Extended);
        Assert.Equal(x.ExpiresAt, shorter.ExpiresAt);

        ExtendedSandbox capped = await c.Sandboxes.ExtendAsync(row.Id, 2592000, new ExtendOptions { IdempotencyKey = "ext-1" });
        Assert.True(capped.Capped);
        Assert.Equal("ext-1", f.Last().Header("Idempotency-Key"));

        f.PendingExtend = 1;
        Started<ExtendedSandbox> s = await c.Sandboxes.StartExtendAsync(row.Id, 600);
        Assert.Equal(RequestKind.Extend, SandboxService.RequestKindOf(s.Pending!.WorkflowId));
        f.PendingExtend = 2;
        ExtendedSandbox waited = await c.Sandboxes.ExtendAsync(row.Id, 600);
        Assert.Equal(row.Id, waited.Id);

        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(row.Id, 10));
        Assert.Equal("validation_error", e.Code);
    }

    [Fact]
    public async Task PauseSuspendAndResumeSendNoKey()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxStateResult p = await c.Sandboxes.PauseAsync(row.Id);
        Assert.Equal("paused", p.Status);
        Assert.Equal("pause", p.Action);
        Assert.False(p.Already);
        SandboxStateResult again = await c.Sandboxes.PauseAsync(row.Id);
        Assert.True(again.Already);

        SandboxStateResult s = await c.Sandboxes.SuspendAsync(row.Id);
        Assert.Equal("suspended", s.Status);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.PauseAsync(row.Id));
        Assert.Equal("sandbox_suspended", e.Code);

        f.ResumeUnavailableNext = true;
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.ResumeAsync(row.Id));
        Assert.Equal("sandbox_resume_unavailable", busy.Code);

        f.PendingState = 2;
        SandboxStateResult r = await c.Sandboxes.ResumeAsync(row.Id);
        Assert.Equal("running", r.Status);
        Assert.Equal("disk", r.From);

        foreach (Seen sent in f.Requests("POST", "/(pause|resume|suspend)$"))
        {
            Assert.Null(sent.Header("Idempotency-Key"));
            Assert.Empty(sent.Raw);
        }

        f.CannotSuspendNext = true;
        ReduException cannot = await TestClient.Fails(() => c.Sandboxes.SuspendAsync(row.Id));
        Assert.Equal("sandbox_cannot_suspend", cannot.Code);

        f.PendingState = 5;
        Started<SandboxStateResult> started = await c.Sandboxes.StartPauseAsync(row.Id);
        Assert.Equal("sandbox-state-" + row.Id, started.Pending!.WorkflowId);
        ReduException stateBusy = await TestClient.Fails(() => c.Sandboxes.StartResumeAsync(row.Id));
        Assert.Equal("sandbox_state_busy", stateBusy.Code);
        RequestState done = await c.Sandboxes.WaitForRequestAsync(started.Pending.WorkflowId);
        Assert.Equal("paused", done.State!.Status);
        Started<SandboxStateResult> now = await c.Sandboxes.StartSuspendAsync(row.Id);
        Assert.True(now.IsDone);
    }

    [Fact]
    public async Task FilesAreWrittenAndReadWhole()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        byte[] data = Encoding.UTF8.GetBytes("print('hi')\n");
        WrittenFile w = await c.Sandboxes.WriteFileAsync(row.Id, "/root/app/my file.py", data, new WriteFileOptions { Mode = "0755" });
        Assert.Equal("/root/app/my file.py", w.Path);
        Assert.Equal(data.Length, w.Bytes);
        Seen put = f.Last();
        Assert.Equal("application/octet-stream", put.Header("Content-Type"));
        Assert.Equal("/root/app/my file.py", put.Query["path"]);
        Assert.Equal("0755", put.Query["mode"]);
        Assert.Equal("0755", f.FileOf(row.Id, "/root/app/my file.py")!.Value.Mode);

        byte[] back = await c.Sandboxes.ReadFileAsync(row.Id, "/root/app/my file.py");
        Assert.Equal(data, back);
        Assert.Equal("application/octet-stream, application/json", f.Last().Header("Accept"));

        WrittenFile empty = await c.Sandboxes.WriteFileAsync(row.Id, "/tmp/empty", Array.Empty<byte>());
        Assert.Equal(0, empty.Bytes);
        Assert.Empty(await c.Sandboxes.ReadFileAsync(row.Id, "/tmp/empty"));

        ReduException nf = await TestClient.Fails(() => c.Sandboxes.ReadFileAsync(row.Id, "/nope"));
        Assert.Equal("file_not_found", nf.Code);
    }

    [Fact]
    public async Task FileArgumentsAreCheckedBeforeAnythingIsSent()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ReadFileAsync(id, "relative/path"));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ReadFileAsync(id, "/a\0b"));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.WriteFileAsync(id, "/big", new byte[SandboxService.FileWriteMaxBytes + 1]));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.WriteFileAsync(id, "/x", new byte[1], new WriteFileOptions { Mode = "rwx" }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Sandboxes.ReadFileRangeAsync(id, "/x", -1));
        Assert.Empty(f.All());
        Assert.Equal(12517376, SandboxService.FileWriteMaxBytes);
        Assert.Equal(8388608, SandboxService.FileReadMaxBytes);
    }

    [Fact]
    public async Task ALargeFileIsReadInRanges()
    {
        using var f = new FakeRedu { FileReadMax = 10 };
        FakeRedu.Row row = f.AddSandbox();
        byte[] data = Enumerable.Range(0, 35).Select(i => (byte)('a' + (i % 26))).ToArray();
        f.PutFile(row.Id, "/data/big.bin", data);
        using ReduClient c = TestClient.Of(f);

        ReduException tooLarge = await TestClient.Fails(() => c.Sandboxes.ReadFileAsync(row.Id, "/data/big.bin"));
        Assert.Equal("file_too_large", tooLarge.Code);
        Assert.Equal(413, tooLarge.Status);

        FileRange part = await c.Sandboxes.ReadFileRangeAsync(row.Id, "/data/big.bin", 5, 4);
        Assert.Equal(5, part.Offset);
        Assert.Equal(9, part.Next);
        Assert.Equal(35, part.Size);
        Assert.Equal(data[5..9], part.Data);
        Assert.Equal("bytes=5-8", f.Last().Header("Range"));

        FileRange toEnd = await c.Sandboxes.ReadFileRangeAsync(row.Id, "/data/big.bin", 30);
        Assert.Equal("bytes=30-", f.Last().Header("Range"));
        Assert.Equal(data[30..], toEnd.Data);

        var parts = new List<FileRange>();
        await foreach (FileRange p in c.Sandboxes.ReadFileRangesAsync(row.Id, "/data/big.bin", new FileReadOptions { ChunkBytes = 8 }))
        {
            parts.Add(p);
        }
        Assert.Equal(new long[] { 0, 8, 16, 24, 32 }, parts.Select(p => p.Offset));
        Assert.Equal(data, parts.SelectMany(p => p.Data).ToArray());

        using var ms = new MemoryStream();
        long n = await c.Sandboxes.ReadLargeFileAsync(row.Id, "/data/big.bin", ms, new FileReadOptions { Offset = 3 });
        Assert.Equal(32, n);
        Assert.Equal(data[3..], ms.ToArray());

        ReduException past = await TestClient.Fails(() => c.Sandboxes.ReadFileRangeAsync(row.Id, "/data/big.bin", 35));
        Assert.Equal("range_not_satisfiable", past.Code);
        var none = new List<FileRange>();
        await foreach (FileRange p in c.Sandboxes.ReadFileRangesAsync(row.Id, "/data/big.bin", new FileReadOptions { Offset = 40 }))
        {
            none.Add(p);
        }
        Assert.Empty(none);
    }

    [Fact]
    public async Task AFileOfUnknownSizeIsReadUntilAnEmptyPartOrTheEnd()
    {
        using var f = new FakeRedu { FileReadMax = 4, UnknownSize = true };
        FakeRedu.Row row = f.AddSandbox();
        byte[] data = Encoding.ASCII.GetBytes("0123456789");
        f.PutFile(row.Id, "/proc/x", data);
        using ReduClient c = TestClient.Of(f);
        FileRange first = await c.Sandboxes.ReadFileRangeAsync(row.Id, "/proc/x", 0);
        Assert.Equal(-1, first.Size);
        using var ms = new MemoryStream();
        Assert.Equal(10, await c.Sandboxes.ReadLargeFileAsync(row.Id, "/proc/x", ms));
        Assert.Equal(data, ms.ToArray());
    }

    [Fact]
    public async Task ABackgroundCommandIsFollowedToItsEnd()
    {
        using var f = new FakeRedu();
        f.CommandScripts.Enqueue(new List<CommandStep>
        {
            new() { Stdout = "building\n" },
            new(),
            new() { Stdout = "done\n", Stderr = "warn\n" },
            new() { Exit = 0 },
        });
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "npm run build", TimeoutMs = 600000 });
        Assert.Equal("{\"command\":\"npm run build\",\"timeout_ms\":600000}", f.Last().Text);

        var seen = new List<CommandOutput>();
        await foreach (CommandOutput o in c.Sandboxes.FollowCommandAsync(row.Id, cmd.Id))
        {
            seen.Add(o);
        }
        Assert.Equal("building\ndone\n", string.Concat(seen.Select(o => o.Stdout)));
        Assert.Equal(CommandStatus.Exited, seen[^1].Command.Status);
        Assert.Equal(0, seen[^1].Command.ExitCode);
        Assert.Equal(1234.5, seen[^1].Command.DurationMs);
        List<Seen> reads = f.Requests("GET", "/commands/[^/]+$");
        Assert.Equal("20000", reads[0].Query["wait_ms"]);
        Assert.Null(reads[0].Query["stdout_offset"]);
        Assert.Equal("9", reads[1].Query["stdout_offset"]);

        CommandEnd end = await c.Sandboxes.WaitForCommandAsync(row.Id, cmd.Id);
        Assert.Equal("building\ndone\n", end.Stdout);
        Assert.Equal("warn\n", end.Stderr);
        Assert.Equal(0, end.Command.ExitCode);

        CommandOutput tail = await c.Sandboxes.GetCommandAsync(row.Id, cmd.Id, new GetCommandOptions { StdoutOffset = 9, StderrOffset = 0, WaitMs = 5 });
        Assert.Equal("done\n", tail.Stdout);
        Assert.Equal(14, tail.StdoutNext);
        Assert.Equal("5", f.Last().Query["wait_ms"]);

        IReadOnlyList<Command> list = await c.Sandboxes.ListCommandsAsync(row.Id);
        Assert.Equal(cmd.Id, Assert.Single(list).Id);
    }

    [Fact]
    public async Task AFollowWaitLongerThanTheApiTakesIsSentAs20000()
    {
        using var f = new FakeRedu();
        f.CommandScripts.Enqueue(new List<CommandStep> { new() { Exit = 0 } });
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "job" });
        await c.Sandboxes.WaitForCommandAsync(row.Id, cmd.Id, new FollowOptions { WaitMs = 30000 });
        List<Seen> reads = f.Requests("GET", "/commands/[^/]+$");
        Assert.NotEmpty(reads);
        Assert.All(reads, r => Assert.Equal("20000", r.Query["wait_ms"]));
    }

    [Fact]
    public async Task OutputWrittenFasterThanReadIsCountedAsLost()
    {
        using var f = new FakeRedu { KeepBytes = 4, MaxOutputBytes = 3 };
        f.CommandScripts.Enqueue(new List<CommandStep> { new() { Stdout = "abcdefgh" }, new() { Exit = 1 } });
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "yes" });
        CommandEnd end = await c.Sandboxes.WaitForCommandAsync(row.Id, cmd.Id);
        Assert.Equal("efgh", end.Stdout);
        Assert.Equal(4, end.StdoutLost);
        Assert.Equal(1, end.Command.ExitCode);
    }

    [Fact]
    public async Task AFollowStopsAtItsTimeoutWithTheOffsetsToGoOnFrom()
    {
        using var f = new FakeRedu();
        f.CommandScripts.Enqueue(Enumerable.Range(0, 1000).Select(_ => new CommandStep { Stdout = "." }).ToList());
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "loop" });
        var got = new StringBuilder();
        ReduException e = await TestClient.Fails(async () =>
        {
            await foreach (CommandOutput o in c.Sandboxes.FollowCommandAsync(row.Id, cmd.Id, new FollowOptions { Timeout = TimeSpan.FromMilliseconds(150) }))
            {
                got.Append(o.Stdout);
            }
        });
        Assert.Equal(ReduErrorCodes.WaitTimeout, e.Code);
        long next = e.Details!.Value.GetProperty("stdout_offset").GetInt64();
        Assert.Equal(got.Length, next);
        Assert.Contains("StdoutOffset " + next.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Hint);
        // Each read waits at most the time left of the follow.
        Assert.All(f.Requests("GET", "/commands/[^/]+$"), s => Assert.InRange(int.Parse(s.Query["wait_ms"] ?? "0", System.Globalization.CultureInfo.InvariantCulture), 0, 150));
    }

    [Fact]
    public async Task ABusyReadIsReadAgain()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "true" });
        var busy = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "sandbox_busy", ["message"] = FakeRedu.Busy.Message, ["hint"] = FakeRedu.Busy.Hint } });
        f.Inject(new Injection { Path = new Regex("/commands/"), Method = "GET", Respond = busy, Times = 2 });
        CommandOutput o = await c.Sandboxes.GetCommandAsync(row.Id, cmd.Id);
        Assert.Equal(cmd.Id, o.Command.Id);
        Assert.Equal(3, f.Requests("GET", "/commands/").Count);

        f.Inject(new Injection { Path = new Regex("/commands/"), Method = "GET", Respond = busy, Times = 3 });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.GetCommandAsync(row.Id, cmd.Id));
        Assert.Equal("sandbox_busy", e.Code);
    }

    [Fact]
    public async Task AStopSendsItsSignal()
    {
        using var f = new FakeRedu();
        f.CommandScripts.Enqueue(new List<CommandStep> { new() { Stdout = "." } });
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "server" });
        Command stopped = await c.Sandboxes.StopCommandAsync(row.Id, cmd.Id, Signals.Kill);
        Assert.Equal(9, stopped.Signal);
        Assert.Equal(CommandStatus.Exited, stopped.Status);
        Assert.Equal("KILL", f.Last().Query["signal"]);
        await c.Sandboxes.StopCommandAsync(row.Id, cmd.Id);
        Assert.Equal("TERM", f.Last().Query["signal"]);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.StopCommandAsync(row.Id, cmd.Id, "STOP"));
        ReduException nf = await TestClient.Fails(() => c.Sandboxes.StopCommandAsync(row.Id, Guid.NewGuid().ToString()));
        Assert.Equal("command_not_found", nf.Code);
    }

    [Fact]
    public async Task ALostCommandEnds()
    {
        using var f = new FakeRedu();
        f.CommandScripts.Enqueue(new List<CommandStep> { new() { Lost = "the sandbox restarted" } });
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        StartedCommand cmd = await c.Sandboxes.StartCommandAsync(row.Id, new CommandInput { Command = "x" });
        CommandEnd end = await c.Sandboxes.WaitForCommandAsync(row.Id, cmd.Id);
        Assert.Equal(CommandStatus.Lost, end.Command.Status);
        Assert.Equal("the sandbox restarted", end.Command.Error);
    }
}
