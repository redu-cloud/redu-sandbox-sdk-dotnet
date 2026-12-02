using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// A create's size and private network, the live resize, and the audit log with its hash chain (the API of 20 Nov 2026,
// the API of 21 Nov 2026).
public class ResizeAuditTests
{
    /// <summary>tests' fixtures/audit-chain.json: the service's own records, and texts hashed by Python's json module.</summary>
    internal static JsonObject Fixture() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Repo.Root(), "tests", "Redu.Sandbox.Sdk.Tests", "fixtures", "audit-chain.json")))!.AsObject();

    internal static List<string> Records() => Fixture()["records"]!.AsArray().Select(r => (string)r!).ToList();

    /// <summary>The service's records 1 to 15 (13 withheld, as redu answers it), and a forged guest record after them when asked.</summary>
    internal static List<JsonNode> Log(bool forged = true)
    {
        JsonObject f = Fixture();
        List<JsonNode> log = Records().Select(t => (JsonNode)JsonValue.Create(t)!).ToList();
        log[12] = f["withheld_13"]!.DeepClone();
        if (forged)
        {
            log.Add(JsonValue.Create((string)f["forged"]!)!);
        }
        return log;
    }

    private static async Task<List<AuditEvent>> All(IAsyncEnumerable<AuditEvent> events)
    {
        var list = new List<AuditEvent>();
        await foreach (AuditEvent e in events)
        {
            list.Add(e);
        }
        return list;
    }

    private static JsonNode? LastBody(FakeRedu f, string method, string path) => f.Requests(method, path).Last().Body;

    // -- a create's size and network ------------------------------------------------------------------------------

    [Fact]
    public async Task ACreateSendsItsSizeAndNetworkAndEveryReadShowsThem()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox s = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Vcpus = 2, MemoryMb = 2048, DiskGb = 8, NetworkId = FakeRedu.NetworkId });
        Assert.Equal("{\"template\":\"ubuntu-node\",\"vcpus\":2,\"memory_mb\":2048,\"disk_gb\":8,\"network_id\":\"" + FakeRedu.NetworkId + "\"}",
            LastBody(f, "POST", "^/v1/sandboxes$")!.ToJsonString());
        Assert.Equal((2, 2048, 10, FakeRedu.NetworkId), (s.Vcpus, s.MemoryMb, s.DiskGb, s.NetworkId));
        Sandbox g = await c.Sandboxes.GetAsync(s.Id);
        Assert.Equal((2, 2048, 10, FakeRedu.NetworkId), (g.Vcpus, g.MemoryMb, g.DiskGb, g.NetworkId));
        Sandbox t = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.Equal("{\"template\":\"ubuntu-node\"}", LastBody(f, "POST", "^/v1/sandboxes$")!.ToJsonString());
        Assert.Equal((1, 1024, 10, (string?)null), (t.Vcpus, t.MemoryMb, t.DiskGb, t.NetworkId));
    }

    [Fact]
    public async Task WhatTheClientRefusesBeforeSending()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        FakeRedu.FakeSnapshot snap = f.AddSnapshot();
        var e = await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = snap.Id, Vcpus = 2 }));
        Assert.Contains("snapshot's size", e.Message, StringComparison.Ordinal);
        e = await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Public = true, NetworkId = FakeRedu.NetworkId }));
        Assert.Contains("not both", e.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", NetworkId = "" }));
        Assert.Empty(f.Requests("POST", "^/v1/sandboxes$"));
    }

    [Fact]
    public async Task TheBoundsAreRedusToCheck()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", MemoryMb = 3000 }));
        Assert.Equal("validation_error", e.Code);
        Assert.Equal("memory_mb", e.Details!.Value[0].GetProperty("path")[0].GetString());
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", NetworkId = "33333333-3333-4333-8333-333333333333" }));
        Assert.Equal((404, SandboxErrorCodes.NetworkNotFound), (e.Status, e.Code));
        f.Inject(new Injection { Method = "POST", Path = new Regex("^/v1/sandboxes$"), Respond = Reply.Json(400, new JsonObject { ["error"] = new JsonObject { ["code"] = "size_unsupported", ["message"] = "This template cannot be made at that size." } }) });
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Vcpus = 4 }));
        Assert.Equal(SandboxErrorCodes.SizeUnsupported, e.Code);
    }

    // -- resize -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AResizeAnswersTheSandboxAtItsNewSize()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox("p1", s => { s["vcpus"] = 1; s["memory_mb"] = 1024; s["disk_gb"] = 10; }).Id;
        ResizedSandbox r = await c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 2, MemoryMb = 2048 });
        Assert.Equal("{\"vcpus\":2,\"memory_mb\":2048}", LastBody(f, "POST", "/resize$")!.ToJsonString());
        Assert.Equal((id, 2, 2048, 10), (r.Id, r.Vcpus, r.MemoryMb, r.DiskGb));
        Assert.Equal((1, 1024, 2, 2048), (r.Resize!.From!.Vcpus, r.Resize.From.MemoryMb, r.Resize.To!.Vcpus, r.Resize.To.MemoryMb));
        Assert.Equal(("GBP", 0.024m), (r.Price!.Currency, r.Price.IdlePerHour));
        await c.Sandboxes.ResizeAsync(id, new ResizeInput { MemoryMb = 4096 });
        Assert.Equal("{\"memory_mb\":4096}", LastBody(f, "POST", "/resize$")!.ToJsonString());
        Assert.Equal(4096, (await c.Sandboxes.GetAsync(id)).MemoryMb);
    }

    [Fact]
    public async Task WhatTheClientRefusesBeforeSendingAResize()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ResizeAsync(id, new ResizeInput()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => c.Sandboxes.ResizeAsync(id, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ResizeAsync("", new ResizeInput { Vcpus = 2 }));
        Assert.Empty(f.Requests("POST", "/resize$"));
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 5 }));
        Assert.Equal("vcpus", e.Details!.Value[0].GetProperty("path")[0].GetString());
    }

    [Fact]
    public async Task A202IsFollowedThroughTheRequest()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingResize = 2;
        Assert.Equal(3, (await c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 3 })).Vcpus);
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-resize-" + id + "$").Count);
        Assert.Equal(RequestKind.Resize, SandboxService.RequestKindOf("sandbox-resize-" + id));
        Assert.Equal(TimeSpan.FromMinutes(20), SandboxService.RequestLimits[RequestKind.Resize]);

        f.PendingResize = 1;
        Started<ResizedSandbox> s = await c.Sandboxes.StartResizeAsync(id, new ResizeInput { Vcpus = 2 });
        Assert.False(s.IsDone);
        Assert.Equal("sandbox-resize-" + id, s.Pending!.WorkflowId);
        Assert.False((await c.Sandboxes.GetRequestAsync(s.Pending.WorkflowId)).Done);
        RequestState st = await c.Sandboxes.GetRequestAsync(s.Pending.WorkflowId);
        Assert.True(st.Done);
        Assert.Equal(RequestKind.Resize, st.Kind);
        Assert.Equal(2, st.Resized!.Resize!.To!.Vcpus);
    }

    [Fact]
    public async Task ResizeNotAvailableAndResizeBusy()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.ResizeOffered = false;
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 2 }));
        Assert.Equal((409, SandboxErrorCodes.ResizeNotAvailable), (e.Status, e.Code));
        f.ResizeOffered = true;
        f.PendingResize = 5;
        await c.Sandboxes.StartResizeAsync(id, new ResizeInput { Vcpus = 2 });
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 3 }));
        Assert.Equal((SandboxErrorCodes.ResizeBusy, "sandbox-resize-" + id), (e.Code, e.WorkflowId));
    }

    [Fact]
    public async Task ALostOutcomeIsThrownAndNeverSentAgain()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Inject(new Injection { Method = "POST", Path = new Regex("/resize$"), Respond = Reply.Json(502, new JsonObject { ["error"] = new JsonObject { ["code"] = "resize_outcome_unknown", ["message"] = "The resize may not have finished: its answer was lost." } }) });
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.ResizeAsync(id, new ResizeInput { Vcpus = 2 }));
        Assert.Equal(SandboxErrorCodes.ResizeOutcomeUnknown, e.Code);
        Assert.Single(f.Requests("POST", "/resize$"));
    }

    [Fact]
    public void EveryNewCodeIsAnAnswerOfRedus()
    {
        string[] codes = typeof(SandboxErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(x => (string)x.GetValue(null)!).ToArray();
        // snapshots and forks 13; a create's size and network, a resize, the logs 13; a change of egress rules 7; volumes
        // at create 8; a lifecycle change 7; template builds 8; secrets 7; SSH and the sessions through the platform 10; a
        // background command's unconfirmed stop 1; a sandbox with no end 2 and the free sandbox 7 (1 Dec 2026)
        Assert.Equal(83, codes.Length);
        foreach (string code in codes)
        {
            Assert.Contains(code, SandboxService.SandboxAnswerCodes);
        }
    }

    // -- the audit log ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task APagePassesEachRecordOnAsItWasWritten()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Audit(id, Log());
        JsonObject fx = Fixture();
        AuditLog page = await c.Sandboxes.GetAuditLogAsync(id);
        Assert.Equal((16L, false), (page.NextSince, page.More));
        Assert.Equal(Enumerable.Range(1, 16).Select(i => (long)i), page.Events.Select(e => e.Seq));
        AuditEvent first = page.Events[0];
        Assert.Equal(Records()[0], first.Text);
        Assert.Equal(new[] { "seq", "t_ns", "mono_ns", "sandbox_id", "source", "kind", "trust", "data", "prev", "h" }, first.Record.Select(kv => kv.Key));
        Assert.Equal((1794026871643201794L, "shim.start", "engine", "host"), (first.TNs!.Value, first.Kind, first.Source, first.Trust));
        Assert.Equal(AuditChain.Genesis, first.Prev);
        Assert.False(first.IsWithheld);
        // numbers stay as written: past 2**53 exact, and a float keeps its fraction
        Assert.Equal("9007199254740993", page.Events[8].Data!["bytes_down"]!.ToJsonString());
        Assert.Equal("1234.0", page.Events[8].Data!["duration_ms"]!.ToJsonString());
        AuditEvent w = page.Events[12];
        Assert.True(w.IsWithheld);
        Assert.Equal(("not_json", 395L, "x.forged", "guest", (string?)fx["withheld_13"]!["at"]), (w.Withheld, w.Bytes!.Value, w.Kind, w.Trust, w.At));
        Assert.Equal((string?)fx["withheld_13"]!["h"], w.H);
        // a lone surrogate a program in the sandbox wrote is read, not refused
        AuditEvent forged = page.Events[15];
        Assert.Equal((string)fx["forged"]!, forged.Text);
        Assert.Equal("\ud800 \udfff", (string)forged.Data!["argv"]![1]!);
        // ToString shows no record's text or data
        Assert.DoesNotContain("argv", page.Events[5].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheChainOfTheWholeLogHolds()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Audit(id, Log());
        var chain = new AuditChain();
        foreach (AuditEvent e in await All(c.Sandboxes.ReadAuditLogAsync(id, new AuditLogOptions { Limit = 4 })))
        {
            chain.Add(e);
        }
        Assert.Equal((16L, 15L, 1L), (chain.Seq, chain.Checked, chain.WithheldCount));
        Assert.Equal(Regex.Match((string)Fixture()["forged"]!, "\"h\": \"([0-9a-f]{64})\"\\}$").Groups[1].Value, chain.H);
        Assert.Equal(new[] { "0", "4", "8", "12" }, f.Requests("GET", "/audit$").Select(r => r.Query["since"] ?? "0"));
        IReadOnlyList<AuditEvent> page = (await c.Sandboxes.GetAuditLogAsync(id)).Events;
        Assert.Equal(15L, AuditChain.Verify(page).Checked);
        AuditChain tail = AuditChain.Verify(page.Skip(10), 10, page[9].H);
        Assert.Equal((16L, 5L, 1L), (tail.Seq, tail.Checked, tail.WithheldCount));
    }

    private static List<AuditEvent> Whole()
    {
        List<string> r = Records();
        return r.Where((_, i) => i != 12).Select(AuditEvent.Of).ToList();
    }

    [Fact]
    public void EveryBreakIsFoundAtItsRecord()
    {
        List<AuditEvent> events = Whole();
        List<string> r = Records();
        var changed = new List<AuditEvent>(events);
        changed[6] = AuditEvent.Of(r[6].Replace("\"exit_code\": 0", "\"exit_code\": 1", StringComparison.Ordinal));
        AuditChainException e = Assert.Throws<AuditChainException>(() => AuditChain.Verify(changed));
        Assert.Equal((7L, AuditChainBreak.Hash), (e.Seq, e.Reason));
        e = Assert.Throws<AuditChainException>(() => AuditChain.Verify(events.Take(4).Concat(events.Skip(5))));
        Assert.Equal((6L, AuditChainBreak.Seq), (e.Seq, e.Reason));
        e = Assert.Throws<AuditChainException>(() => AuditChain.Verify(events));
        Assert.Equal((14L, AuditChainBreak.Seq), (e.Seq, e.Reason));
        AuditEvent other = AuditEvent.Of(new Regex("\"prev\": \"[0-9a-f]{64}\"").Replace(r[3], "\"prev\": \"" + new string('1', 64) + "\"", 1));
        e = Assert.Throws<AuditChainException>(() => AuditChain.Verify(events.Take(3).Append(other)));
        Assert.Equal((4L, AuditChainBreak.Prev), (e.Seq, e.Reason));
        e = Assert.Throws<AuditChainException>(() => AuditChain.Verify(events.Skip(1)));
        Assert.Equal((2L, AuditChainBreak.Seq), (e.Seq, e.Reason));
        // nothing changes at a break: the chain goes on from the last record that held
        var chain = new AuditChain();
        foreach (AuditEvent ev in events.Take(3))
        {
            chain.Add(ev);
        }
        Assert.Throws<AuditChainException>(() => chain.Add(events[4]));
        Assert.Equal((3L, 3L), (chain.Seq, chain.Checked));
        Assert.Equal(4L, chain.Add(events[3]).Seq);
    }

    [Fact]
    public async Task APageReadWithKindChecksEachRecordAlone()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Audit(id, Log());
        AuditLog page = await c.Sandboxes.GetAuditLogAsync(id, kinds: new[] { "exec", "file" });
        Assert.Equal("exec,file", f.Requests("GET", "/audit$").Last().Query["kind"]);
        Assert.Equal(new[] { "exec.request", "exec.result", "file.write", "file.read" }, page.Events.Select(e => e.Kind));
        Assert.Equal(4L, AuditChain.VerifyEach(page.Events));
        Assert.Throws<AuditChainException>(() => AuditChain.Verify(page.Events));
        Assert.Equal(2, (await c.Sandboxes.GetAuditLogAsync(id, kinds: new[] { "vm.paused" })).Events.Count);
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync(id, kinds: new[] { "Exec" }));
        Assert.Equal("kind", e.Details!.Value[0].GetProperty("path")[0].GetString());
    }

    [Fact]
    public void TheHashIsPythonsForEveryVector()
    {
        JsonObject fx = Fixture();
        int n = 0;
        foreach (JsonNode? v in fx["vectors"]!.AsArray())
        {
            Assert.Equal((string)v!["canonical"]!, AuditChain.Canonical((string)v["text"]!));
            Assert.Equal((string)v["h"]!, AuditChain.Digest((string)v["text"]!));
            n++;
        }
        Assert.True(n >= 9); // a known positive: the vectors were read
        foreach (JsonNode? t in fx["not_json"]!.AsArray())
        {
            Assert.ThrowsAny<FormatException>(() => AuditChain.Canonical((string)t!));
        }
    }

    [Fact]
    public void FloatsAsPythonWritesThem()
    {
        var cases = new (double F, string Want)[]
        {
            (0.1, "0.1"), (12.0, "12.0"), (1e16, "1e+16"), (1e15, "1000000000000000.0"), (0.0001, "0.0001"), (0.00001, "1e-05"),
            (-2.5e-07, "-2.5e-07"), (5e-324, "5e-324"), (-0.0, "-0.0"), (1.7976931348623157e308, "1.7976931348623157e+308"),
            (123456789.0, "123456789.0"), (double.PositiveInfinity, "Infinity"), (2.2250738585072014e-308, "2.2250738585072014e-308"),
            (9.999999999999999e22, "1e+23"), (2e-3, "0.002"),
        };
        foreach ((double v, string want) in cases)
        {
            Assert.Equal(want, AuditJson.PythonFloat(v));
        }
    }

    [Fact]
    public async Task ThePagesNeverAskTheSameSinceTwice()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        string stuck = "{\"events\":[" + Records()[0] + "],\"next_since\":0,\"more\":true}";
        f.Inject(new Injection { Method = "GET", Path = new Regex("/" + id + "/audit$"), Times = 10, Respond = Reply.Text(200, stuck, "application/json") });
        Assert.Single(await All(c.Sandboxes.ReadAuditLogAsync(id)));
        Assert.Single(f.Requests("GET", "/audit$"));
        string other = f.AddSandbox().Id;
        Assert.Empty(await All(c.Sandboxes.ReadAuditLogAsync(other, new AuditLogOptions { Since = 7 })));
    }

    [Fact]
    public async Task ABusyReadIsAskedAgain()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Audit(id, Log());
        f.PendingAuditLog = 1;
        Reply Busy()
        {
            Reply r = Reply.Json(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "too_many_log_reads", ["message"] = "Too many sandbox logs are being read at once." } });
            r.Headers["Retry-After"] = "0";
            return r;
        }
        f.Inject(new Injection { Method = "GET", Path = new Regex("/audit$"), Respond = Busy() });
        Assert.Equal(16, (await c.Sandboxes.GetAuditLogAsync(id)).Events.Count);
        Assert.Equal(3, f.Requests("GET", "/audit$").Count);
        f.Inject(new Injection { Method = "GET", Path = new Regex("/audit$"), Times = 3, Respond = Busy() });
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync(id));
        Assert.Equal((SandboxErrorCodes.TooManyLogReads, TimeSpan.Zero), (e.Code, e.RetryAfter!.Value));
    }

    [Fact]
    public async Task Refusals()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Inject(new Injection { Method = "GET", Path = new Regex("/audit$"), Respond = Reply.Json(502, new JsonObject { ["error"] = new JsonObject { ["code"] = "event_log_unreadable", ["message"] = "The sandbox's log cannot be read past this point." } }) });
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync(id, since: 3));
        Assert.Equal(SandboxErrorCodes.EventLogUnreadable, e.Code);
        Assert.Single(f.Requests("GET", "/audit$"));
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync("00000000-0000-4000-8000-000000000000"));
        Assert.Equal("sandbox_not_found", e.Code);
        f.Inject(new Injection { Method = "GET", Path = new Regex("/audit$"), Respond = Reply.Json(200, new JsonObject { ["events"] = new JsonArray(1), ["next_since"] = 1, ["more"] = false }) });
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync(id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        f.Inject(new Injection { Method = "GET", Path = new Regex("/audit$"), Respond = Reply.Text(200, "{\"events\": [", "application/json") });
        e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.GetAuditLogAsync(id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Sandboxes.GetAuditLogAsync(id, since: -1));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.GetAuditLogAsync(id, kinds: new string[] { null! }));
    }
}
