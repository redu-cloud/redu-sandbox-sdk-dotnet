using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// Snapshots, a create from a snapshot, forks, egress rules and the connection log (the API of 20 Nov 2026,
// the API of 20 Nov 2026).
public class SnapshotsForkEgressTests
{
    /// <summary>
    /// A wait that ends in seconds: a failure that redu answers as the request's outcome must end the wait at once, and
    /// if a change ever read it again as a lost answer, the test fails with wait_timeout instead of polling for the
    /// request's whole limit (40 minutes).
    /// </summary>
    private static CreateOptions Bounded() => new() { WaitTimeout = TimeSpan.FromSeconds(3) };

    private static JsonObject Connect(string host, int port) => new()
    {
        ["type"] = "connect",
        ["at"] = "2026-11-20T10:00:00.000Z",
        ["host"] = host,
        ["claimed_host"] = null,
        ["address"] = "151.101.0.223",
        ["requested_address"] = null,
        ["port"] = port,
        ["protocol"] = "tls",
    };

    private static async Task<List<EgressEvent>> All(IAsyncEnumerable<EgressEvent> events)
    {
        var list = new List<EgressEvent>();
        await foreach (EgressEvent e in events)
        {
            list.Add(e);
        }
        return list;
    }

    // -- snapshots: take

    [Fact]
    public async Task ATakeAnswersTheSnapshot()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxSnapshot s = await c.Sandboxes.TakeSnapshotAsync(row.Id, "before-upgrade");
        Seen sent = f.Last();
        Assert.Equal("POST", sent.Method);
        Assert.Equal("/v1/sandboxes/" + row.Id + "/snapshots", sent.Path);
        Assert.Equal("{\"name\":\"before-upgrade\"}", sent.Text);
        Assert.Null(sent.Header("Idempotency-Key"));
        Assert.Equal("before-upgrade", s.Name);
        Assert.Equal(row.Id, s.SandboxId);
        Assert.Equal("ubuntu-node", s.Template);
        Assert.Equal(SnapshotStatus.Available, s.Status);
        Assert.True(s.IsAvailable);
        Assert.Equal(1, s.Vcpus);
        Assert.Equal(1024, s.MemoryMb);
        Assert.Equal(10, s.DiskGb);
        Assert.Equal(5368709120L, s.SizeBytes); // past an int
        Assert.NotNull(s.CreatedAt);

        SandboxSnapshot unnamed = await c.Sandboxes.TakeSnapshotAsync(row.Id);
        Assert.Equal("{}", f.Last().Text); // no name: an empty object, never no body (ReplayTests says why)
        Assert.Null(unnamed.Name);
        Assert.NotEqual(s.Id, unnamed.Id);

        await c.Sandboxes.TakeSnapshotAsync(row.Id, null, new CreateOptions { IdempotencyKey = "snap-1" });
        Assert.Equal("snap-1", f.Last().Header("Idempotency-Key"));
    }

    [Fact]
    public async Task ATakeThatAnswered202IsFollowedAsACreateIs()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.PendingSnapshot = 2;
        SandboxSnapshot s = await c.Sandboxes.TakeSnapshotAsync(row.Id, "slow");
        Assert.Equal("slow", s.Name);
        Assert.Equal(3, f.Requests("GET", "/requests/sandbox-snapshot-" + row.Id + "$").Count);

        f.PendingSnapshot = 1;
        Started<SandboxSnapshot> started = await c.Sandboxes.StartTakeSnapshotAsync(row.Id);
        Assert.False(started.IsDone);
        Assert.Equal("sandbox-snapshot-" + row.Id, started.Pending!.WorkflowId);
        Assert.Equal(RequestKind.TakeSnapshot, SandboxService.RequestKindOf(started.Pending.WorkflowId));
        RequestState st = await c.Sandboxes.WaitForRequestAsync(started.Pending.WorkflowId);
        Assert.True(st.Done);
        Assert.Equal(RequestKind.TakeSnapshot, st.Kind);
        Assert.NotNull(st.Snapshot);
        Assert.Null(st.Sandbox);
    }

    [Fact]
    public async Task SnapshotOutcomeUnknownIsNotNotTaken()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        // After a 202 the take ends in outcome unknown: redu's own answer, so it is the outcome and is not read again
        // (a 503 without a code of redu's would be).
        f.PendingSnapshot = 1;
        f.NextSnapshotFailure = FakeRedu.SnapshotOutcomeUnknown;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id, null, Bounded()));
        Assert.Equal(503, e.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotOutcomeUnknown, e.Code);
        Assert.NotEqual(SandboxErrorCodes.SnapshotNotTaken, e.Code);
        Assert.Equal("sandbox-snapshot-" + row.Id, e.WorkflowId);
        Assert.Equal(2, f.Requests("GET", "/requests/").Count);
        Assert.Single(f.Requests("POST", "/snapshots$"));

        f.NextSnapshotFailure = FakeRedu.SnapshotNotTaken;
        ReduException n = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id));
        Assert.Equal(503, n.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotNotTaken, n.Code);
        Assert.Equal("It is safe to try again.", n.Hint);
        Assert.Equal(2, f.Requests("POST", "/snapshots$").Count); // never sent again by the client
    }

    [Fact]
    public async Task ATakeIsRefusedAsReduRefusesIt()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.NextSnapshotFailure = FakeRedu.SnapshotSandboxBusy;
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id));
        Assert.Equal(409, busy.Status);
        Assert.Equal(SandboxErrorCodes.SandboxBusyForSnapshot, busy.Code);

        await c.Sandboxes.SuspendAsync(row.Id);
        Assert.Equal(SandboxErrorCodes.SnapshotNotPossible, (await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id))).Code);
        await c.Sandboxes.ResumeAsync(row.Id);

        f.SnapshotLimit = 1;
        await c.Sandboxes.TakeSnapshotAsync(row.Id);
        ReduException limit = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id));
        Assert.Equal(409, limit.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotLimitReached, limit.Code);

        Assert.Equal("sandbox_not_found", (await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(Guid.NewGuid().ToString()))).Code);
        int before = f.All().Count;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.TakeSnapshotAsync(""));
        Assert.Equal(before, f.All().Count);
    }

    [Fact]
    public async Task OneTakeAtATimePerSandbox()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.PendingSnapshot = 3;
        Started<SandboxSnapshot> first = await c.Sandboxes.StartTakeSnapshotAsync(row.Id);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id));
        Assert.Equal(409, e.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotInProgress, e.Code);
        Assert.NotNull((await c.Sandboxes.WaitForRequestAsync(first.Pending!.WorkflowId)).Snapshot);
    }

    [Fact]
    public async Task ATakeWhoseAnswerIsLostIsNotSentAgain()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        await c.Sandboxes.ListAsync(); // a kept-alive connection, the one the take goes out on
        f.Inject(new Injection { Method = "POST", Path = new Regex("/snapshots$"), DropAfter = true });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id, "once"));
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
        Assert.Single(f.Requests("POST", "/snapshots$"));
        Assert.Single(await c.Sandboxes.ListSnapshotsAsync()); // it was taken: the answer alone was lost
    }

    [Fact]
    public async Task ARateLimitedTakeIsSentAgainWithItsKey()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        // redu's rate limits answer before any route runs, so the take was not started: sent again, same key
        Reply limited = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited", ["message"] = "Slow down." } });
        limited.Headers["Retry-After"] = "0";
        f.Inject(new Injection { Method = "POST", Path = new Regex("/snapshots$"), Respond = limited });
        await c.Sandboxes.TakeSnapshotAsync(row.Id, null, new CreateOptions { IdempotencyKey = "snap-2" });
        List<Seen> posts = f.Requests("POST", "/snapshots$");
        Assert.Equal(2, posts.Count);
        Assert.All(posts, p => Assert.Equal("snap-2", p.Header("Idempotency-Key")));
        Assert.Single(await c.Sandboxes.ListSnapshotsAsync());
    }

    [Fact]
    public async Task AHeldReadOfARequestIsWaitedFor()
    {
        // redu holds GET /v1/sandboxes/requests/{id} up to 10 s while the request runs: the client's request timeout
        // (120 s by default, 20 s in these tests) must outlast that hold, or every read would be cut.
        Assert.True(ReduClient.DefaultRequestTimeout >= TimeSpan.FromSeconds(30));
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.PendingSnapshot = 1;
        f.Inject(new Injection { Method = "GET", Path = new Regex("/requests/"), Delay = TimeSpan.FromMilliseconds(1500) });
        Assert.NotEmpty((await c.Sandboxes.TakeSnapshotAsync(row.Id)).Id);
        Assert.Equal(2, f.Requests("GET", "/requests/").Count);
    }

    // -- snapshots: list, get, delete

    [Fact]
    public async Task SnapshotsAreListedOldestFirstAndReadOneByOne()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxSnapshot a = await c.Sandboxes.TakeSnapshotAsync(row.Id, "a");
        SandboxSnapshot b = await c.Sandboxes.TakeSnapshotAsync(row.Id, "b");
        f.AddSnapshot("p2"); // another account's
        IReadOnlyList<SandboxSnapshot> list = await c.Sandboxes.ListSnapshotsAsync();
        Assert.Equal(new[] { a, b }, list);
        Assert.Equal(b, await c.Sandboxes.GetSnapshotAsync(b.Id));
        Assert.Equal("/v1/sandboxes/snapshots/" + b.Id, f.Last().Path);
        ReduException nf = await TestClient.Fails(() => c.Sandboxes.GetSnapshotAsync(Guid.NewGuid().ToString()));
        Assert.Equal(404, nf.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotNotFound, nf.Code);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.GetSnapshotAsync("not-a-uuid"))).Code);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.GetSnapshotAsync(""));
    }

    [Fact]
    public async Task APendingListOfSnapshotsIsAskedAgain()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        f.PendingSnapshotList = 2;
        Assert.Empty(await c.Sandboxes.ListSnapshotsAsync());
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/snapshots$").Count);
    }

    [Fact]
    public async Task ADeleteSendsNoBodyAndTheSnapshotIsGone()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxSnapshot s = await c.Sandboxes.TakeSnapshotAsync(row.Id);
        await c.Sandboxes.DeleteSnapshotAsync(s.Id);
        Assert.Equal("DELETE", f.Last().Method);
        Assert.Equal("/v1/sandboxes/snapshots/" + s.Id, f.Last().Path);
        Assert.Empty(f.Last().Raw);
        Assert.Empty(await c.Sandboxes.ListSnapshotsAsync());
        Assert.Equal(SandboxErrorCodes.SnapshotNotFound, (await TestClient.Fails(() => c.Sandboxes.DeleteSnapshotAsync(s.Id))).Code);
    }

    [Fact]
    public async Task ADeleteThatAnswered202IsFollowed()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxSnapshot s = await c.Sandboxes.TakeSnapshotAsync(row.Id);
        f.PendingSnapshotDelete = 2;
        PendingRequest? d = await c.Sandboxes.StartDeleteSnapshotAsync(s.Id);
        Assert.NotNull(d);
        Assert.StartsWith("sandbox-snapshot-delete-" + s.Id + "-", d!.WorkflowId);
        Assert.Equal(RequestKind.DeleteSnapshot, SandboxService.RequestKindOf(d.WorkflowId));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.DeleteSnapshotAsync(s.Id)); // another delete holds it
        Assert.Equal(409, e.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotDeleting, e.Code);
        RequestState st = await c.Sandboxes.WaitForRequestAsync(d.WorkflowId);
        Assert.True(st.Done);
        Assert.Equal(RequestKind.DeleteSnapshot, st.Kind);
        Assert.Null(f.SnapshotOf(s.Id));

        SandboxSnapshot t = await c.Sandboxes.TakeSnapshotAsync(row.Id);
        f.PendingSnapshotDelete = 1;
        await c.Sandboxes.DeleteSnapshotAsync(t.Id);
        Assert.Null(f.SnapshotOf(t.Id));
    }

    [Fact]
    public void TheKindsAndLimitsOfSnapshotsAndForks()
    {
        const string u = "11111111-2222-4333-8444-555555555555";
        Assert.Equal(RequestKind.TakeSnapshot, SandboxService.RequestKindOf("sandbox-snapshot-" + u));
        Assert.Equal(RequestKind.TakeSnapshot, SandboxService.RequestKindOf("SANDBOX-SNAPSHOT-" + u.ToUpperInvariant()));
        Assert.Equal(RequestKind.DeleteSnapshot, SandboxService.RequestKindOf("sandbox-snapshot-delete-" + u + "-" + u));
        Assert.Equal(RequestKind.Fork, SandboxService.RequestKindOf("sandbox-fork-" + u));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-snapshot-get-" + u + "-" + u)); // a read's id, never followed
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-snapshots-p1-" + u));
        Assert.Equal(TimeSpan.FromMinutes(40), SandboxService.RequestLimits[RequestKind.TakeSnapshot]);
        Assert.Equal(TimeSpan.FromMinutes(30), SandboxService.RequestLimits[RequestKind.DeleteSnapshot]);
        Assert.Equal(TimeSpan.FromMinutes(45), SandboxService.RequestLimits[RequestKind.Fork]);
    }

    [Fact]
    public void EveryCodeOfSnapshotsAndForksIsAnAnswerOfRedus()
    {
        // A 5xx that carries one of these is redu's answer about the request, never a lost answer that is read again.
        string[] codes = typeof(SandboxErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(fi => (string)fi.GetValue(null)!).ToArray();
        // snapshots and forks 13; a create's size and network, a resize, the logs 13; a change of egress rules 7; volumes
        // at create 8; a lifecycle change 7; template builds 8; secrets 7; SSH and the sessions through the platform 10; a
        // background command's unconfirmed stop 1; a sandbox with no end 2 and the free sandbox 7 (1 Dec 2026)
        Assert.Equal(83, codes.Length);
        foreach (string code in codes)
        {
            Assert.Contains(code, SandboxService.SandboxAnswerCodes);
            Assert.False(SandboxService.IsNoAnswer(new ReduException(503, code, "redu's answer")));
        }
        // a proxy's 503 is not one (the known negative)
        Assert.True(SandboxService.IsNoAnswer(new ReduException(503, "service_unavailable", "a proxy's page")));
    }

    // -- a create from a snapshot

    [Fact]
    public async Task ACreateFromASnapshotSendsTheSnapshotInPlaceOfATemplate()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        SandboxSnapshot s = await c.Sandboxes.TakeSnapshotAsync(row.Id);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = s.Id, Name = "again", TimeoutS = 600 });
        Assert.Equal("{\"snapshot\":\"" + s.Id + "\",\"name\":\"again\",\"timeout_s\":600}", f.Last().Text);
        Assert.Equal(s.Id, sb.FromSnapshot);
        Assert.Equal("ubuntu-node", sb.Template);
        Assert.Null(sb.ForkedFrom);

        // exactly one of the two, refused before anything is sent
        int before = f.All().Count;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Snapshot = s.Id }));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput()));
        Assert.Equal(before, f.All().Count);
    }

    [Fact]
    public async Task ACreateFromASnapshotIsRefusedAsReduRefusesIt()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        ReduException nf = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = Guid.NewGuid().ToString() }));
        Assert.Equal(404, nf.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotNotFound, nf.Code);

        FakeRedu.FakeSnapshot creating = f.AddSnapshot(edit: x => x.Status = SnapshotStatus.Creating);
        ReduException un = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = creating.Id }));
        Assert.Equal(409, un.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotUnavailable, un.Code);

        FakeRedu.FakeSnapshot ok = f.AddSnapshot();
        f.PendingCreate = 1;
        f.NextCreateFailure = FakeRedu.SnapshotServerUnavailable;
        ReduException down = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = ok.Id }, Bounded()));
        Assert.Equal(503, down.Status);
        Assert.Equal(SandboxErrorCodes.SnapshotServerUnavailable, down.Code);
        Assert.StartsWith("sandbox-create-", down.WorkflowId);
        Assert.Equal(2, f.Requests("GET", "/requests/").Count); // redu's own answer: not read again

        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = "not-a-uuid" }))).Code);
        Assert.Empty(await c.Sandboxes.ListAsync()); // no refusal made a sandbox
    }

    // -- fork

    [Fact]
    public async Task AForkWithEveryDefaultSendsAnEmptyObject()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        FakeRedu.Row pub = f.AddSandbox(edit: s => { s["public"] = true; s["dns"] = new JsonArray(); });
        using ReduClient c = TestClient.Of(f);
        Sandbox copy = await c.Sandboxes.ForkAsync(pub.Id);
        Seen sent = f.Last();
        Assert.Equal("POST", sent.Method);
        Assert.Equal("/v1/sandboxes/" + pub.Id + "/fork", sent.Path);
        Assert.Equal("{}", sent.Text); // no field: an empty object, never no body (ReplayTests says why)
        Assert.Equal("application/json", sent.Header("Content-Type"));
        Assert.Null(sent.Header("Idempotency-Key"));
        Assert.NotEqual(pub.Id, copy.Id);
        Assert.Equal(pub.Id, copy.ForkedFrom);
        Assert.Null(copy.FromSnapshot);
        Assert.True(copy.Public);
        Assert.Equal("running", copy.Status);

        Sandbox plain = await c.Sandboxes.ForkAsync(row.Id, new ForkInput());
        Assert.Null(plain.Name);
        Assert.False(plain.Public);
        Assert.Equal("{}", f.Last().Text);
    }

    [Fact]
    public async Task AForkSendsItsFields()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        Sandbox copy = await c.Sandboxes.ForkAsync(row.Id,
            new ForkInput { Name = "try-2", TimeoutS = 600, Env = new Dictionary<string, string> { ["A"] = "1" }, MaxSpend = 1.5m },
            new CreateOptions { IdempotencyKey = "fork-1" });
        Assert.Equal("{\"name\":\"try-2\",\"timeout_s\":600,\"env\":{\"A\":\"1\"},\"max_spend\":1.5}", f.Last().Text);
        Assert.Equal("fork-1", f.Last().Header("Idempotency-Key"));
        Assert.Equal("try-2", copy.Name);
        Assert.Equal(1.5m, copy.MaxSpend);
        Assert.Equal(row.Id, copy.ForkedFrom);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id, new ForkInput { TimeoutS = 5 }))).Code);
    }

    [Fact]
    public async Task AForkThatAnswered202IsFollowed()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.PendingFork = 2;
        Sandbox copy = await c.Sandboxes.ForkAsync(row.Id);
        Assert.Equal(row.Id, copy.ForkedFrom);
        Assert.Equal(3, f.Requests("GET", "/requests/sandbox-fork-").Count);

        f.PendingFork = 1;
        Started<Sandbox> s = await c.Sandboxes.StartForkAsync(row.Id);
        Assert.False(s.IsDone);
        Assert.Equal(RequestKind.Fork, SandboxService.RequestKindOf(s.Pending!.WorkflowId));
        RequestState st = await c.Sandboxes.WaitForRequestAsync(s.Pending.WorkflowId);
        Assert.Equal(RequestKind.Fork, st.Kind);
        Assert.Equal(row.Id, st.Sandbox!.ForkedFrom);
    }

    [Fact]
    public async Task AForkIsRefusedAsReduRefusesIt()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.NextForkFailure = FakeRedu.ForkNotNow;
        ReduException notNow = await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id));
        Assert.Equal(409, notNow.Status);
        Assert.Equal(SandboxErrorCodes.ForkNotNow, notNow.Code);

        f.NextForkFailure = FakeRedu.ForkUnsupported;
        Assert.Equal(SandboxErrorCodes.ForkUnsupported, (await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id))).Code);

        f.PendingFork = 1;
        f.NextForkFailure = FakeRedu.ForkNoRoom;
        ReduException room = await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id, null, Bounded()));
        Assert.Equal(503, room.Status);
        Assert.Equal(SandboxErrorCodes.ForkNoRoom, room.Code);
        Assert.StartsWith("sandbox-fork-", room.WorkflowId);
        Assert.Equal(2, f.Requests("GET", "/requests/").Count); // redu's own answer: not read again

        f.RowOf(row.Id).Deleting = true;
        Assert.Equal("sandbox_not_running", (await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id))).Code);
        Assert.Equal("sandbox_not_found", (await TestClient.Fails(() => c.Sandboxes.ForkAsync(Guid.NewGuid().ToString()))).Code);
        Assert.Single(await c.Sandboxes.ListAsync()); // no refusal made a copy
    }

    [Fact]
    public async Task AForkWhoseAnswerIsLostIsNotSentAgain()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        await c.Sandboxes.ListAsync();
        f.Inject(new Injection { Method = "POST", Path = new Regex("/fork$"), DropAfter = true });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id, null, new CreateOptions { IdempotencyKey = "fork-2" }));
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
        Assert.Single(f.Requests("POST", "/fork$"));
        Assert.Equal(2, (await c.Sandboxes.ListAsync()).Count); // the copy was made: the answer alone was lost
    }

    [Fact]
    public async Task AWaitTimeoutSaysNotToForkOrTakeAgainBlindly()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.PendingFork = 100000;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ForkAsync(row.Id, null, new CreateOptions { WaitTimeout = TimeSpan.FromMilliseconds(60) }));
        Assert.Equal(ReduErrorCodes.WaitTimeout, e.Code);
        Assert.Contains("Do not fork the sandbox again", e.Hint);

        f.PendingSnapshot = 100000;
        ReduException t = await TestClient.Fails(() => c.Sandboxes.TakeSnapshotAsync(row.Id, null, new CreateOptions { WaitTimeout = TimeSpan.FromMilliseconds(60) }));
        Assert.Equal(ReduErrorCodes.WaitTimeout, t.Code);
        Assert.Contains("list the snapshots before taking another", t.Hint);
    }

    // -- egress rules

    [Fact]
    public async Task ACreateSendsItsEgressRulesAndReadsThemBack()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        EgressPolicy egress = EgressPolicy.DenyByDefault(
            EgressRule.AllowHosts("pypi.org", "*.pythonhosted.org").OnPorts(443),
            EgressRule.AllowCidrs("198.51.100.0/24").OnPortRange(8000, 8999),
            EgressRule.DenyPorts(25, 465));
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = egress });
        Assert.Equal("{\"template\":\"ubuntu-node\",\"egress\":{\"default_action\":\"deny\",\"rules\":[" +
            "{\"action\":\"allow\",\"hosts\":[\"pypi.org\",\"*.pythonhosted.org\"],\"ports\":[443]}," +
            "{\"action\":\"allow\",\"cidrs\":[\"198.51.100.0/24\"],\"ports\":[\"8000-8999\"]}," +
            "{\"action\":\"deny\",\"ports\":[25,465]}]}}", f.Last().Text);
        SandboxEgress e = sb.Egress!;
        Assert.Equal(EgressActions.Deny, e.DefaultAction);
        Assert.False(e.AllowsAll);
        Assert.NotNull(e.UpdatedAt);
        Assert.Equal(3, e.Rules.Count);
        Assert.Equal(egress.Rules, e.Rules); // read back as written: ports 443 and "8000-8999" alike
        Assert.Equal(new[] { "443" }, e.Rules[0].Ports!);
        Assert.Equal(new[] { "8000-8999" }, e.Rules[1].Ports!);
        Assert.Null(e.Rules[1].Hosts);
        Assert.Equal(e, (await c.Sandboxes.GetAsync(sb.Id)).Egress);
        Assert.NotEqual<EgressPolicy>(egress, e); // a policy and a sandbox's view of it are two types
        Assert.Equal(egress, EgressPolicy.DenyByDefault(egress.Rules.ToArray()));

        // the same rules for another sandbox, from the first one's view: a SandboxEgress is an EgressPolicy
        await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = e });
        Assert.Equal(f.Requests("POST", "^/v1/sandboxes$")[0].Text, f.Last().Text);
        Assert.Contains("pypi.org", e.ToString());
    }

    [Fact]
    public async Task ASandboxWithoutRulesAllowsEverything()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.GetAsync(row.Id);
        Assert.True(sb.Egress!.AllowsAll);
        Assert.Equal(EgressActions.Allow, sb.Egress.DefaultAction);
        Assert.Null(sb.Egress.UpdatedAt);
        Assert.Null(sb.FromSnapshot);
        Assert.Null(sb.ForkedFrom);

        f.EgressRules = false; // an API from before egress rules
        Assert.Null((await c.Sandboxes.GetAsync(row.Id)).Egress);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = EgressPolicy.AllowByDefault() }));
        Assert.Equal("validation_error", e.Code);
        Assert.Contains("egress", e.Message);
    }

    [Fact]
    public async Task EgressRulesAreRefusedAsReduRefusesThem()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        var both = new EgressRule { Action = EgressActions.Deny, Hosts = new[] { "a.example.com" }, Cidrs = new[] { "192.0.2.0/24" } };
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = EgressPolicy.AllowByDefault(both) }));
        Assert.Equal(400, e.Status);
        Assert.Equal("validation_error", e.Code);
        Assert.Equal("A rule gives hosts or cidrs, not both: write two rules", e.Message);
        ReduException range = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Egress = EgressPolicy.DenyByDefault(EgressRule.AllowPorts().OnPortRange(9000, 8000)),
        }));
        Assert.Equal("validation_error", range.Code);
    }

    [Fact]
    public async Task AForkKeepsItsOriginalsRules()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Egress = EgressPolicy.DenyByDefault(EgressRule.AllowHosts("github.com")),
        });
        Sandbox copy = await c.Sandboxes.ForkAsync(sb.Id);
        Assert.Equal(sb.Egress, copy.Egress);
        Assert.Equal("github.com", Assert.Single(copy.Egress!.Rules).Hosts![0]);
    }

    [Fact]
    public void RulesAreEqualByWhatTheyHold()
    {
        EgressRule a = EgressRule.AllowHosts("pypi.org").OnPorts(443);
        EgressRule b = new() { Action = EgressActions.Allow, Hosts = new List<string> { "pypi.org" }, Ports = new[] { "443" } };
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, a with { Action = EgressActions.Deny });
        Assert.NotEqual(a, a.OnPorts(80));
        Assert.Equal(new[] { "443", "80" }, a.OnPorts(80).Ports!);
        Assert.Equal(new[] { "443" }, a.Ports!); // a rule is never changed in place
        Assert.True(EgressPolicy.AllowByDefault().AllowsAll);
        Assert.False(EgressPolicy.AllowByDefault(a).AllowsAll);
        Assert.False(EgressPolicy.DenyByDefault().AllowsAll);
    }

    // -- the connection log

    [Fact]
    public async Task OnePageOfTheConnectionLog()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.Log(row.Id,
            Connect("pypi.org", 443),
            new JsonObject { ["type"] = "denied", ["at"] = null, ["connect_seq"] = 1, ["rule"] = 2 },
            new JsonObject { ["type"] = "closed", ["at"] = null, ["connect_seq"] = 1, ["bytes_out"] = 512, ["bytes_in"] = 6000000000L, ["duration_ms"] = 12.5 },
            new JsonObject { ["type"] = "failed", ["at"] = null, ["connect_seq"] = 1 },
            new JsonObject { ["type"] = "denied", ["at"] = null, ["connect_seq"] = 1, ["rule"] = "default" },
            new JsonObject
            {
                ["type"] = "refused",
                ["at"] = null,
                ["reason"] = "too_fast",
                ["counts"] = new JsonObject { ["too_many_open"] = 0, ["too_fast"] = 3, ["local_address"] = 0 },
                ["address"] = "192.0.2.1",
                ["port"] = 80,
            });
        EgressLog page = await c.Sandboxes.GetEgressLogAsync(row.Id);
        Assert.Empty(f.Last().Query); // since 0 and redu's own limit: neither is sent
        Assert.Equal(6, page.Events.Count);
        Assert.Equal(6, page.NextSince);
        Assert.False(page.More);
        EgressEvent cn = page.Events[0];
        Assert.Equal(EgressEventTypes.Connect, cn.Type);
        Assert.Equal(1, cn.Seq);
        Assert.Equal("2026-11-20T10:00:00.000Z", cn.At);
        Assert.Equal("pypi.org", cn.Host);
        Assert.Equal(443, cn.Port);
        Assert.Equal("tls", cn.Protocol);
        Assert.Equal("151.101.0.223", cn.Address);
        Assert.Null(cn.ClaimedHost);
        Assert.Null(cn.ConnectSeq);
        EgressEvent d = page.Events[1];
        Assert.Equal(EgressEventTypes.Denied, d.Type);
        Assert.Equal("2", d.Rule);
        Assert.Equal(1L, d.ConnectSeq);
        EgressEvent closed = page.Events[2];
        Assert.Equal(512L, closed.BytesOut);
        Assert.Equal(6000000000L, closed.BytesIn);
        Assert.Equal(12.5, closed.DurationMs);
        Assert.Equal(EgressEventTypes.Failed, page.Events[3].Type);
        Assert.Equal(EgressEvent.DefaultRule, page.Events[4].Rule);
        EgressEvent r = page.Events[5];
        Assert.Equal(EgressEventTypes.Refused, r.Type);
        Assert.Equal(EgressRefusalReasons.TooFast, r.Reason);
        Assert.Equal(3L, r.Counts![EgressRefusalReasons.TooFast]);
        Assert.Equal(80, r.Port);

        EgressLog next = await c.Sandboxes.GetEgressLogAsync(row.Id, since: 4, limit: 1);
        Assert.Equal("4", f.Last().Query["since"]);
        Assert.Equal("1", f.Last().Query["limit"]);
        Assert.Equal(5, Assert.Single(next.Events).Seq);
        Assert.Equal(5, next.NextSince);
        Assert.True(next.More);
    }

    [Fact]
    public async Task TheConnectionLogIsRefusedAsReduRefusesIt()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        int before = f.All().Count;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Sandboxes.GetEgressLogAsync(row.Id, -1, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Sandboxes.GetEgressLogAsync(row.Id, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Since = -1 }));
        Assert.Throws<ArgumentException>(() => c.Sandboxes.ReadEgressLogAsync(""));
        Assert.Equal(before, f.All().Count);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.GetEgressLogAsync(row.Id, 0, 501))).Code);
        Assert.Equal("sandbox_not_found", (await TestClient.Fails(() => c.Sandboxes.GetEgressLogAsync(Guid.NewGuid().ToString()))).Code);
    }

    [Fact]
    public async Task APendingReadOfTheLogIsAskedAgain()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.Log(row.Id, Connect("pypi.org", 443));
        f.PendingEgressLog = 2;
        Assert.Single((await c.Sandboxes.GetEgressLogAsync(row.Id)).Events);
        Assert.Equal(3, f.Requests("GET", "/egress/log$").Count);
    }

    [Fact]
    public async Task ReadEgressLogFollowsThePagesToTheEnd()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        for (int i = 0; i < 5; i++)
        {
            f.Log(row.Id, Connect("h" + i + ".example.com", 443));
        }
        List<EgressEvent> got = await All(c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Limit = 2 }));
        Assert.Equal(new[] { "h0.example.com", "h1.example.com", "h2.example.com", "h3.example.com", "h4.example.com" }, got.Select(e => e.Host ?? ""));
        List<Seen> reads = f.Requests("GET", "/egress/log$");
        Assert.Equal(3, reads.Count); // 2, 2, and the last 1 with more false
        Assert.Equal("2", reads[0].Query["limit"]);
        Assert.Null(reads[0].Query["since"]);
        Assert.Equal("4", reads[2].Query["since"]);

        // later: only what came after, read on from the Seq of the last event
        f.Log(row.Id, Connect("late.example.com", 443));
        List<EgressEvent> late = await All(c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Since = got[^1].Seq }));
        Assert.Equal(new[] { "late.example.com" }, late.Select(e => e.Host ?? ""));
        // nothing new: one read, and nothing
        int n = f.Requests("GET", "/egress/log$").Count;
        Assert.Empty(await All(c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Since = late[^1].Seq })));
        Assert.Equal(n + 1, f.Requests("GET", "/egress/log$").Count);
    }

    [Fact]
    public async Task AnEmptyPageWithMoreReadsOn()
    {
        // A read scans a bounded number of records: when all of them are a command's, the page is empty, more is true
        // and next_since has moved on. That is not the end of the log.
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.EgressScan = 3;
        f.Log(row.Id, null, null, null, null, null, null, null, Connect("after.example.com", 443));
        EgressEvent only = Assert.Single(await All(c.Sandboxes.ReadEgressLogAsync(row.Id)));
        Assert.Equal(8, only.Seq);
        Assert.Equal(3, f.Requests("GET", "/egress/log$").Count);
    }

    [Fact]
    public async Task ReadEgressLogNeverAsksTheSameSinceTwice()
    {
        // An answer whose next_since does not move past the since asked for, with more true, would ask the same page
        // forever: it ends the read instead, and an event at or before the since asked for is never yielded.
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        Reply stuck = Reply.Json(200, new JsonObject
        {
            ["events"] = new JsonArray { new JsonObject { ["type"] = "connect", ["seq"] = 7, ["host"] = "old.example.com" } },
            ["next_since"] = 7,
            ["more"] = true,
        });
        f.Inject(new Injection { Method = "GET", Path = new Regex("/egress/log$"), Times = 100, Respond = stuck });
        List<EgressEvent> got = await All(c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Since = 3 }));
        Assert.Equal(7, Assert.Single(got).Seq); // seq 7 once, from the page asked from 3
        List<Seen> reads = f.Requests("GET", "/egress/log$");
        Assert.Equal(2, reads.Count);
        Assert.Equal("3", reads[0].Query["since"]);
        Assert.Equal("7", reads[1].Query["since"]);
    }

    [Fact]
    public async Task ANextSinceThatGoesBackEndsTheRead()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        Reply back = Reply.Json(200, new JsonObject { ["events"] = new JsonArray(), ["next_since"] = 2, ["more"] = true });
        f.Inject(new Injection { Method = "GET", Path = new Regex("/egress/log$"), Times = 100, Respond = back });
        Assert.Empty(await All(c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Since = 9 })));
        Assert.Single(f.Requests("GET", "/egress/log$"));
    }

    [Fact]
    public async Task ReadEgressLogStopsWhenItsReaderDoes()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        f.Log(row.Id, Connect("a.example.com", 443), Connect("b.example.com", 443));
        await foreach (EgressEvent e in c.Sandboxes.ReadEgressLogAsync(row.Id, new EgressLogOptions { Limit = 1 }))
        {
            Assert.Equal("a.example.com", e.Host);
            break;
        }
        Assert.Single(f.Requests("GET", "/egress/log$"));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ReduException canceled = await TestClient.Fails(() => All(c.Sandboxes.ReadEgressLogAsync(row.Id, null, cts.Token)));
        Assert.Equal(ReduErrorCodes.Canceled, canceled.Code);
        Assert.Single(f.Requests("GET", "/egress/log$"));
    }
}
