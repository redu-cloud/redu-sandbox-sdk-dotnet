using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// The routes of the API of 27 Nov 2026, against the fake redu: a sandbox's lifecycle (and IdlePauseS at create
// and fork), the account's limits, ended sandboxes, templates built from container images, secrets bound to hosts, SSH,
// and the terminal over the platform's websocket.
public class LifecycleTemplatesSecretsSshTests
{
    private const string U = "11111111-1111-4111-8111-111111111111";
    private const string Key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl me@laptop";
    private const string SecretValue = "sk-test-0123456789-never-echoed";

    private static Seen Last(FakeRedu f, string method, string path) => f.Requests(method, path).Last();

    private static string? LastBody(FakeRedu f, string method, string path) => Last(f, method, path).Body?.ToJsonString();

    private static string Text(ReduException e) => e.ToString() + " " + e.Describe() + " " + (e.Details?.GetRawText() ?? "");

    private static List<SecretInput> OneSecret(string name = "TOKEN", params string[] hosts) =>
        new() { new SecretInput { Name = name, Value = SecretValue, Hosts = hosts.Length > 0 ? hosts : new[] { "api.example.com" } } };

    // -- sizes ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task MemorySizesStartAt1024AndReduRefuses512()
    {
        Assert.Equal(new[] { 1024, 2048, 4096, 8192 }, SandboxService.SandboxMemoryMb);
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", MemoryMb = 512 }));
        Assert.Equal((400, "validation_error"), (e.Status, e.Code));
        string id = f.AddSandbox().Id;
        e = await TestClient.Fails(() => c.Sandboxes.ResizeAsync(id, new ResizeInput { MemoryMb = 512 }));
        Assert.Equal((400, "validation_error"), (e.Status, e.Code));
    }

    // -- lifecycle ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetLifecycleShowsTheIdlePauseTheEndAndTheSpendInOneView()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        FakeRedu.Row s = f.AddSandbox(edit: x => { x["idle_pause_s"] = 300; x["spend"] = 0.2m; x["max_spend"] = 1m; });
        SandboxLifecycle l = await c.Sandboxes.GetLifecycleAsync(s.Id);
        Assert.Equal("/v1/sandboxes/" + s.Id + "/lifecycle", f.Last().Path);
        Assert.Equal((s.Id, (int?)300, true, 0.2m, (decimal?)1m), (l.Id, l.IdlePauseS, l.IdlePauseChangeable, l.Spend, l.MaxSpend));
        Assert.Null(l.KeySpendCap);
        Assert.Equal((string)s.Sb["expires_at"]!, l.ExpiresAt);
        Assert.NotNull(l.MaxExpiresAt);
    }

    [Fact]
    public async Task GetLifecycleReadsA202AgainAndAnotherAccountsIsNotFound()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingLifecycleRead = 1;
        Assert.Equal(id, (await c.Sandboxes.GetLifecycleAsync(id)).Id);
        Assert.Equal(2, f.Requests("GET", "/lifecycle$").Count);
        string other = f.AddSandbox("p2").Id;
        Assert.Equal("sandbox_not_found", (await TestClient.Fails(() => c.Sandboxes.GetLifecycleAsync(other))).Code);
    }

    [Fact]
    public async Task SetLifecycleSendsOnlyTheFieldsGivenAndNoIdempotencyKey()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox(edit: x => { x["max_spend"] = 2m; x["spend"] = 0.1m; }).Id;
        LifecycleChanged a = await c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { IdlePauseS = 600 });
        Assert.Equal("{\"idle_pause_s\":600}", LastBody(f, "PUT", "/lifecycle$"));
        Assert.Null(Last(f, "PUT", "/lifecycle$").Header("Idempotency-Key"));
        Assert.Equal(new IdlePauseChange { From = null, To = 600 }, a.Changed.IdlePauseS);
        Assert.Null(a.Changed.MaxSpend);
        Assert.Null(a.Changed.ExpiresAt);
        Assert.Equal(600, a.IdlePauseS);
        // RemoveMaxSpend sends max_spend null, which removes the cap
        LifecycleChanged b = await c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { RemoveMaxSpend = true, TimeoutS = 7200 });
        Assert.Equal("{\"timeout_s\":7200,\"max_spend\":null}", LastBody(f, "PUT", "/lifecycle$"));
        Assert.Equal(new MaxSpendChange { From = 2m, To = null }, b.Changed.MaxSpend);
        Assert.True(b.Changed.ExpiresAt!.Extended);
        Assert.False(b.Changed.ExpiresAt.Capped);
        Assert.Null(b.MaxSpend);
        Assert.False(b.AsRecorded);
        await c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { MaxSpend = 5m });
        Assert.Equal("{\"max_spend\":5}", LastBody(f, "PUT", "/lifecycle$"));
    }

    [Fact]
    public async Task SetLifecycleWaitsOnA202AndABusyErrorCarriesTheChangeUnderWay()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        string wf = "sandbox-lifecycle-" + id;
        f.PendingLifecycle = 2;
        LifecycleChanged a = await c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { IdlePauseS = 0 });
        Assert.Equal(new IdlePauseChange { From = null, To = 0 }, a.Changed.IdlePauseS);
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/requests/" + wf + "$").Count);
        Assert.Single(f.Requests("PUT", "/lifecycle$"));
        f.PendingLifecycle = 1;
        Started<LifecycleChanged> s = await c.Sandboxes.StartSetLifecycleAsync(id, new LifecycleInput { TimeoutS = 600 });
        Assert.Equal(wf, s.Pending!.WorkflowId);
        Assert.Equal(RequestKind.Lifecycle, SandboxService.RequestKindOf(wf));
        Assert.Equal(TimeSpan.FromMinutes(25), SandboxService.RequestLimits[RequestKind.Lifecycle]);
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { TimeoutS = 600 }));
        Assert.Equal((409, SandboxErrorCodes.LifecycleBusy, wf), (busy.Status, busy.Code, busy.WorkflowId));
        RequestState st = await c.Sandboxes.WaitForRequestAsync(wf);
        Assert.True(st.Done);
        Assert.Equal(RequestKind.Lifecycle, st.Kind);
        Assert.NotNull(st.Lifecycle!.Changed.ExpiresAt);
    }

    [Fact]
    public async Task SetLifecycleRefusalsAndAFailureThatSaysWhatItApplied()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox(edit: x => x["spend"] = 0.5m).Id;
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput()));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { MaxSpend = 3m, RemoveMaxSpend = true }));
        await Assert.ThrowsAsync<ArgumentNullException>(() => c.Sandboxes.SetLifecycleAsync(id, null!));
        Assert.Empty(f.Requests("PUT", "/lifecycle$"));
        ReduException below = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { MaxSpend = 0.4m }));
        Assert.Equal((409, SandboxErrorCodes.MaxSpendBelowSpend), (below.Status, below.Code));
        Assert.Null(LifecycleChanges.AppliedOf(below));
        f.IdlePauseChangeable = false;
        Assert.Equal(SandboxErrorCodes.IdlePauseNotChangeable, (await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { IdlePauseS = 60 }))).Code);
        f.IdlePauseChangeable = true;
        f.NextLifecycleFailure = FakeRedu.IdlePauseOutcomeUnknown with
        {
            Extra = new JsonObject { ["applied"] = new JsonObject { ["max_spend"] = new JsonObject { ["from"] = null, ["to"] = 5 } } },
        };
        ReduException e = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { MaxSpend = 5m, IdlePauseS = 60 }));
        Assert.Equal((502, SandboxErrorCodes.IdlePauseOutcomeUnknown), (e.Status, e.Code));
        LifecycleChanges applied = LifecycleChanges.AppliedOf(e)!;
        Assert.Equal(new MaxSpendChange { From = null, To = 5m }, applied.MaxSpend);
        Assert.Null(applied.IdlePauseS);
        // a 502 of redu's own is its answer, never read again as a lost one
        Assert.Contains(SandboxErrorCodes.IdlePauseOutcomeUnknown, SandboxService.SandboxAnswerCodes);
        Assert.Equal(3, f.Requests("PUT", "/lifecycle$").Count);
    }

    [Fact]
    public async Task IdlePauseAtCreateAndAtForkAndAForkWithoutItKeepsTheOriginals()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox s = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", IdlePauseS = 120 });
        Assert.Equal(120, Last(f, "POST", "^/v1/sandboxes$").Body!["idle_pause_s"]!.GetValue<int>());
        Assert.Equal(120, s.IdlePauseS);
        Sandbox copy = await c.Sandboxes.ForkAsync(s.Id, new ForkInput { IdlePauseS = 30 });
        Assert.Equal("{\"idle_pause_s\":30}", LastBody(f, "POST", "/fork$"));
        Assert.Equal(30, copy.IdlePauseS);
        Assert.Equal(120, (await c.Sandboxes.ForkAsync(s.Id)).IdlePauseS);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", IdlePauseS = 86401 }))).Code);
    }

    // -- limits and ended sandboxes -------------------------------------------------------------------------------------

    [Fact]
    public async Task LimitsShowWhatCountsAndWhatIsLeft()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        f.AddSandbox(edit: x => { x["vcpus"] = 2; x["memory_mb"] = 2048; x["disk_gb"] = 4; });
        f.AddSandbox(edit: x => { x["vcpus"] = 1; x["memory_mb"] = 1024; x["disk_gb"] = 4; x["status"] = "paused"; });
        f.AddSandbox("p2", x => x["vcpus"] = 4);
        f.PendingLimits = 1;
        SandboxLimits l = await c.Sandboxes.LimitsAsync();
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes/limits$").Count);
        Assert.Equal(new SandboxResourceCounts { Sandboxes = 2, Vcpus = 3, MemoryMb = 3072, DiskGb = 8 }, l.Used);
        Assert.Equal(new SandboxResourceCounts { Sandboxes = 8, Vcpus = 13, MemoryMb = 29696, DiskGb = 92 }, l.Available);
        Assert.Equal(new SandboxResourceCounts { Sandboxes = 10, Vcpus = 16, MemoryMb = 32768, DiskGb = 100 }, l.Limits);
        Assert.Equal(new SandboxStatusCounts { Starting = 0, Running = 1, Paused = 1, Suspended = 0 }, l.ByStatus);
        Assert.Equal(new SnapshotCounts { Limit = 10, Used = 0 }, l.Snapshots);
        Assert.Contains("support@redu.cloud", l.Raise);
        Assert.NotEmpty(l.Counted);
    }

    [Fact]
    public async Task ListEndedPagesWithLimitAndCursorNewestEndFirstAndGetEndedReadsOne()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        JsonObject old = f.AddEnded(edit: x => x["end_reason"] = "expired", ago: TimeSpan.FromHours(3));
        JsonObject mid = f.AddEnded(edit: x => { x["end_reason"] = "max_spend"; x["spend"] = 1m; x["max_spend"] = 1m; }, ago: TimeSpan.FromHours(2));
        JsonObject recent = f.AddEnded(ago: TimeSpan.FromHours(1));
        f.AddEnded("p2");
        EndedSandboxPage p1 = await c.Sandboxes.ListEndedAsync(limit: 2);
        Assert.Equal(("ended", "2"), (f.Last().Query["state"], f.Last().Query["limit"]));
        Assert.Equal(new[] { (string)recent["id"]!, (string)mid["id"]! }, p1.Sandboxes.Select(x => x.Id));
        Assert.NotNull(p1.NextCursor);
        EndedSandboxPage p2 = await c.Sandboxes.ListEndedAsync(limit: 2, cursor: p1.NextCursor);
        Assert.Equal(p1.NextCursor, f.Last().Query["cursor"]);
        Assert.Equal(new[] { (string)old["id"]! }, p2.Sandboxes.Select(x => x.Id));
        Assert.Null(p2.NextCursor);
        EndedSandboxPage all = await c.Sandboxes.ListEndedAsync();
        Assert.Null(f.Last().Query["limit"]);
        Assert.Equal(3, all.Sandboxes.Count);
        EndedSandbox one = await c.Sandboxes.GetEndedAsync((string)mid["id"]!);
        Assert.Equal("ended", f.Last().Query["state"]);
        Assert.Equal(((string)mid["id"]!, "ended", EndReasons.MaxSpend, 1m, (decimal?)1m), (one.Id, one.Status, one.EndReason, one.Spend, one.MaxSpend));
        Assert.NotNull(one.ReadableUntil);
        Assert.NotNull(one.EndedAt);
    }

    [Fact]
    public async Task GetEndedOfALiveSandboxIsNotFoundAndALimitOutOfRangeIsRefused()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string live = f.AddSandbox().Id;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.GetEndedAsync(live));
        Assert.Equal((404, "sandbox_not_found"), (e.Status, e.Code));
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.ListEndedAsync(limit: SandboxService.EndedPageMaxLimit + 1))).Code);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ListEndedAsync(cursor: ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Sandboxes.ListEndedAsync(limit: -1));
    }

    // -- templates built from container images -------------------------------------------------------------------------

    [Fact]
    public async Task BuildTemplateSendsRegistryAuthOnceAndAcreateUsesTheTemplateItMade()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        var input = new TemplateBuildInput
        {
            Name = "my-py",
            Image = "ghcr.io/acme/app:1.0",
            MemoryMb = 2048,
            RegistryAuth = new RegistryAuth { Username = "acme", Password = "tok-secret" },
        };
        TemplateBuild b = await c.Sandboxes.BuildTemplateAsync(input);
        Assert.Equal("/v1/sandboxes/templates/builds", f.Last().Path);
        Assert.Equal("{\"name\":\"my-py\",\"image\":\"ghcr.io/acme/app:1.0\",\"memory_mb\":2048,\"registry_auth\":{\"username\":\"acme\",\"password\":\"tok-secret\"}}",
            LastBody(f, "POST", "/templates/builds$"));
        Assert.Null(f.Last().Header("Idempotency-Key"));
        Assert.Equal(("my-py", TemplateBuildStatus.Queued, (string?)null, (int?)2048, false), (b.Name, b.Status, b.TemplateId, b.MemoryMb, b.HasEnded));
        Assert.DoesNotContain("tok-secret", b.ToString());
        Assert.DoesNotContain("tok-secret", input.ToString());
        Assert.Equal("GBP", b.Price!.Currency);
        Assert.Null(b.Log);
        Assert.Equal(new[] { b.Id }, (await c.Sandboxes.ListTemplateBuildsAsync()).Select(x => x.Id));
        f.FinishBuild(b.Id);
        TemplateBuild done = await c.Sandboxes.GetTemplateBuildAsync(b.Id);
        Assert.Equal((TemplateBuildStatus.Done, true), (done.Status, done.HasEnded));
        Assert.Contains("registering", done.Log);
        Assert.NotNull(done.TemplateId);
        Assert.NotNull(done.Price!.PerMonth);
        Sandbox s = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = done.TemplateId! });
        Assert.Equal("my-py", s.Template);
    }

    [Fact]
    public async Task BuildTemplateWaitsOnA202ThroughItsRequest()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        f.PendingBuild = 2;
        TemplateBuild b = await c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "slow", Image = "python:3.12" });
        Assert.Equal(TemplateBuildStatus.Queued, b.Status);
        List<Seen> reads = f.Requests("GET", "^/v1/sandboxes/requests/sandbox-template-build-");
        Assert.Equal(3, reads.Count);
        Assert.Equal(RequestKind.TemplateBuild, SandboxService.RequestKindOf(reads[0].Path.Split('/').Last()));
        Assert.Equal(TimeSpan.FromMinutes(12), SandboxService.RequestLimits[RequestKind.TemplateBuild]);
        // a build's read and its delete are not requests read there
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-template-build-get-" + U + "-" + U));
        f.FinishBuild(b.Id); // one build at a time
        f.PendingBuild = 1;
        Started<TemplateBuild> s = await c.Sandboxes.StartBuildTemplateAsync(new TemplateBuildInput { Name = "slower", Image = "python:3.12" });
        Assert.Matches("^sandbox-template-build-[0-9a-f-]{36}$", s.Pending!.WorkflowId);
        RequestState st = await c.Sandboxes.WaitForRequestAsync(s.Pending.WorkflowId);
        Assert.Equal((RequestKind.TemplateBuild, "slower"), (st.Kind, st.Build!.Name));
    }

    [Fact]
    public async Task OneBuildAtATimeANameOnceAndTheClientsOwnChecks()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        await c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "one", Image = "python:3.12" });
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "two", Image = "python:3.12" }));
        Assert.Equal((409, SandboxErrorCodes.TemplateBuildInProgress), (busy.Status, busy.Code));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "x" }));
        await Assert.ThrowsAsync<ArgumentNullException>(() => c.Sandboxes.BuildTemplateAsync(null!));
        var noPassword = new TemplateBuildInput { Name = "x", Image = "y", RegistryAuth = new RegistryAuth { Username = "u", Password = null! } };
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.BuildTemplateAsync(noPassword));
        Assert.Equal(2, f.Requests("POST", "/templates/builds$").Count);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "x", Image = "python:3.12", MemoryMb = 512 }))).Code);
        // credentials in the image are refused by redu: they go in RegistryAuth
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "x", Image = "user:pw@ghcr.io/a/b" }))).Code);
        string id = (await c.Sandboxes.ListTemplateBuildsAsync()).Single().Id;
        f.FinishBuild(id);
        ReduException taken = await TestClient.Fails(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "one", Image = "python:3.12" }));
        Assert.Equal(SandboxErrorCodes.TemplateNameTaken, taken.Code);
    }

    [Fact]
    public async Task CancelTemplateBuildCancelsFinishesForgetsOrIsPending()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        TemplateBuild b = await c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "c1", Image = "python:3.12" });
        TemplateBuildCancel x = await c.Sandboxes.CancelTemplateBuildAsync(b.Id);
        Assert.Equal("DELETE", f.Last().Method);
        Assert.Equal((b.Id, TemplateBuildCancelStatus.Cancelling), (x.Id, x.Status));
        Assert.NotNull(x.Message);
        Assert.True((await c.Sandboxes.GetTemplateBuildAsync(b.Id)).CancelRequested);
        f.FinishBuild(b.Id, TemplateBuildStatus.Registering);
        TemplateBuildCancel fin = await c.Sandboxes.CancelTemplateBuildAsync(b.Id);
        Assert.Equal(TemplateBuildCancelStatus.Finishing, fin.Status);
        Assert.NotNull(fin.Hint);
        f.FinishBuild(b.Id, TemplateBuildStatus.Failed);
        Assert.Equal(new TemplateBuildCancel { Id = b.Id, Status = TemplateBuildCancelStatus.Forgotten }, await c.Sandboxes.CancelTemplateBuildAsync(b.Id));
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CancelTemplateBuildAsync(b.Id));
        Assert.Equal((404, SandboxErrorCodes.TemplateBuildNotFound), (e.Status, e.Code));
        // no answer within redu's wait: cancel it again; its id is not read at /requests
        string wf = "sandbox-template-build-delete-" + U + "-" + U;
        f.Inject(new Injection
        {
            Method = "DELETE",
            Path = new Regex("/templates/builds/"),
            Respond = Reply.Json(202, new JsonObject { ["status"] = "pending", ["workflow_id"] = wf, ["message"] = "Cancel it again in a moment." }),
        });
        TemplateBuildCancel p = await c.Sandboxes.CancelTemplateBuildAsync(U);
        Assert.Equal((U, TemplateBuildCancelStatus.Pending, wf), (p.Id, p.Status, p.WorkflowId));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf(wf));
    }

    [Fact]
    public async Task DeleteTemplateNamesTheSnapshotsThatNeedItAndWaitsOnA202()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        TemplateBuild b = await c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "d1", Image = "python:3.12" });
        string tid = (string)f.FinishBuild(b.Id)["template_id"]!;
        FakeRedu.PrivateTemplate t = f.PrivateTemplateOf(tid)!;
        t.Snapshots.Add(new JsonObject { ["id"] = U, ["name"] = "before-upgrade" });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.DeleteTemplateAsync(tid));
        Assert.Equal((409, SandboxErrorCodes.TemplateInUse), (e.Status, e.Code));
        JsonElement snap = e.Details!.Value.GetProperty("snapshots")[0];
        Assert.Equal((U, "before-upgrade"), (snap.GetProperty("id").GetString(), snap.GetProperty("name").GetString()));
        t.Snapshots.Clear();
        f.PendingTemplateDelete = 1;
        await c.Sandboxes.DeleteTemplateAsync(tid);
        List<Seen> reads = f.Requests("GET", "^/v1/sandboxes/requests/sandbox-template-delete-");
        Assert.Equal(2, reads.Count);
        Assert.Equal(RequestKind.DeleteTemplate, SandboxService.RequestKindOf(reads[0].Path.Split('/').Last()));
        Assert.Equal(TimeSpan.FromMinutes(10), SandboxService.RequestLimits[RequestKind.DeleteTemplate]);
        Assert.Null(f.PrivateTemplateOf(tid));
        ReduException gone = await TestClient.Fails(() => c.Sandboxes.DeleteTemplateAsync(tid));
        Assert.Equal((404, "template_not_found"), (gone.Status, gone.Code));
    }

    [Fact]
    public async Task StartDeleteTemplateHandsBackThe202AndAFailureAtItsEndCarriesTheSnapshots()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        TemplateBuild b = await c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "d2", Image = "python:3.12" });
        string tid = (string)f.FinishBuild(b.Id)["template_id"]!;
        f.PrivateTemplateOf(tid)!.Snapshots.Add(new JsonObject { ["id"] = U, ["name"] = null });
        f.PendingTemplateDelete = 1;
        PendingRequest p = (await c.Sandboxes.StartDeleteTemplateAsync(tid))!;
        Assert.StartsWith("sandbox-template-delete-" + tid + "-", p.WorkflowId);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.WaitForRequestAsync(p.WorkflowId));
        Assert.Equal((SandboxErrorCodes.TemplateInUse, p.WorkflowId), (e.Code, e.WorkflowId));
        Assert.Equal(JsonValueKind.Null, e.Details!.Value.GetProperty("snapshots")[0].GetProperty("name").ValueKind);
    }

    // -- secrets --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SecretsAtCreateAreSentOnceAndEveryReadShowsNamesAndHostsOnly()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox s = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Secrets = OneSecret("OPENAI_API_KEY", "api.openai.com") });
        Assert.Equal("[{\"name\":\"OPENAI_API_KEY\",\"value\":\"" + SecretValue + "\",\"hosts\":[\"api.openai.com\"]}]",
            Last(f, "POST", "^/v1/sandboxes$").Body!["secrets"]!.ToJsonString());
        SecretView v = Assert.Single(s.Secrets!);
        Assert.Equal("OPENAI_API_KEY", v.Name);
        Assert.Equal(new[] { "api.openai.com" }, v.Hosts);
        Sandbox read = await c.Sandboxes.GetAsync(s.Id);
        Assert.DoesNotContain(SecretValue, read.ToString());
        Assert.Equal("OPENAI_API_KEY", Assert.Single(read.Secrets!).Name);
        // an empty list is left out; a name also in env is refused by redu
        await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Secrets = new List<SecretInput>() });
        Assert.Null(Last(f, "POST", "^/v1/sandboxes$").Body!["secrets"]);
        ReduException clash = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Env = new Dictionary<string, string> { ["TOKEN"] = "x" },
            Secrets = OneSecret(),
        }));
        Assert.Equal("validation_error", clash.Code);
        Assert.DoesNotContain(SecretValue, Text(clash));
    }

    [Fact]
    public async Task SetSecretsReplacesThemAndRemoveSecretsRemovesThemThroughTheirRequest()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        SandboxSecrets a = await c.Sandboxes.SetSecretsAsync(id, OneSecret("TOKEN", "api.example.com", "API.Example.com."));
        Assert.Equal("PUT", f.Last().Method);
        Assert.Equal("{\"secrets\":[{\"name\":\"TOKEN\",\"value\":\"" + SecretValue + "\",\"hosts\":[\"api.example.com\",\"API.Example.com.\"]}]}", LastBody(f, "PUT", "/secrets$"));
        Assert.Equal(id, a.Id);
        Assert.Equal("TOKEN", a.Secrets[0].Name);
        Assert.Equal(new[] { "api.example.com" }, a.Secrets[0].Hosts);
        Assert.DoesNotContain(SecretValue, a.ToString());
        Assert.Equal("TOKEN", Assert.Single((await c.Sandboxes.GetAsync(id)).Secrets!).Name);
        f.PendingSecrets = 1;
        SandboxSecrets r = await c.Sandboxes.RemoveSecretsAsync(id);
        Assert.Empty(f.Requests("DELETE", "/secrets$").Single().Raw);
        Assert.Empty(r.Secrets);
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-secrets-" + id + "$").Count);
        Assert.Equal(RequestKind.Secrets, SandboxService.RequestKindOf("sandbox-secrets-" + id));
        Assert.Equal(TimeSpan.FromMinutes(55), SandboxService.RequestLimits[RequestKind.Secrets]);
        // an empty list removes them too
        await c.Sandboxes.SetSecretsAsync(id, new List<SecretInput>());
        Assert.Equal("{\"secrets\":[]}", LastBody(f, "PUT", "/secrets$"));
    }

    [Fact]
    public async Task ASecretsValueIsNeverInAnErrorOrAPrint()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        ReduException bad = await TestClient.Fails(() => c.Sandboxes.SetSecretsAsync(id, OneSecret("lower")));
        Assert.Equal("validation_error", bad.Code);
        Assert.DoesNotContain(SecretValue, Text(bad));
        f.NextSecretsFailure = FakeRedu.SecretsOutcomeUnknown;
        ReduException lost = await TestClient.Fails(() => c.Sandboxes.SetSecretsAsync(id, OneSecret()));
        Assert.Equal((502, SandboxErrorCodes.SecretsOutcomeUnknown), (lost.Status, lost.Code));
        Assert.DoesNotContain(SecretValue, Text(lost));
        // redu's own 502: thrown at once, never sent again
        Assert.Equal(2, f.Requests("PUT", "/secrets$").Count);
        // refused before sending: named by place and name, never by value
        var noHosts = new List<SecretInput> { new() { Name = "TOKEN", Value = SecretValue, Hosts = null! } };
        ArgumentException te = await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.SetSecretsAsync(id, noHosts));
        Assert.Contains("secrets[0] (TOKEN)", te.Message);
        Assert.DoesNotContain(SecretValue, te.ToString());
        var noName = new List<SecretInput> { new() { Name = "", Value = SecretValue, Hosts = new[] { "a.example.com" } } };
        ArgumentException te2 = await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Secrets = noName }));
        Assert.Contains("Secrets[0]", te2.Message);
        Assert.DoesNotContain(SecretValue, te2.ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.SetSecretsAsync(id, new List<SecretInput> { null! }));
        await Assert.ThrowsAsync<ArgumentNullException>(() => c.Sandboxes.SetSecretsAsync(id, null!));
        Assert.Equal(2, f.Requests("PUT", "/secrets$").Count);
        SecretInput one = OneSecret()[0];
        Assert.DoesNotContain(SecretValue, one.ToString());
        Assert.Contains("(hidden)", one.ToString());
        Assert.Contains("TOKEN", one.ToString());
    }

    [Fact]
    public async Task OneChangeOfSecretsAtATimeAndSecretsUnsupported()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingSecrets = 3;
        Started<SandboxSecrets> s = await c.Sandboxes.StartRemoveSecretsAsync(id);
        Assert.Equal("sandbox-secrets-" + id, s.Pending!.WorkflowId);
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.SetSecretsAsync(id, new List<SecretInput>()));
        Assert.Equal((SandboxErrorCodes.SecretsChangeBusy, "sandbox-secrets-" + id), (busy.Code, busy.WorkflowId));
        string other = f.AddSandbox().Id;
        f.NextSecretsFailure = FakeRedu.SecretsUnsupported;
        Assert.Equal(SandboxErrorCodes.SecretsUnsupported, (await TestClient.Fails(() => c.Sandboxes.SetSecretsAsync(other, new List<SecretInput>()))).Code);
    }

    // -- SSH ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SshUnavailableWhereThePlatformHasNoSsh()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        Assert.Equal(SandboxErrorCodes.SshUnavailable, (await TestClient.Fails(() => c.Sandboxes.GetSshAsync(id))).Code);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenSshAsync(id));
        Assert.Equal((409, SandboxErrorCodes.SshUnavailable), (e.Status, e.Code));
        Assert.Single(f.Requests("POST", "/ssh$"));
    }

    [Fact]
    public async Task AddGetAndRemoveSshKeys()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        SandboxSsh added = await c.Sandboxes.AddSshKeyAsync(id, Key);
        Assert.Equal("/v1/sandboxes/" + id + "/ssh/keys", f.Last().Path);
        Assert.Equal("{\"key\":\"" + Key + "\"}", LastBody(f, "POST", "/ssh/keys$"));
        Assert.Equal(SshServerStates.Running, added.Server);
        SshKey k = Assert.Single(added.Keys);
        Assert.Matches("^SHA256:[A-Za-z0-9+/]{43}$", k.Fingerprint);
        Assert.Equal(("ssh-ed25519", "me@laptop"), (k.Type, k.Comment));
        Assert.Equal("root", added.Connect!.User);
        Assert.Contains(id, added.Connect.SshConfig);
        Assert.NotEmpty(added.KnownHosts);
        Assert.NotEmpty(added.HostKeys);
        f.PendingSshRead = 1;
        Assert.Equal(k.Fingerprint, (await c.Sandboxes.GetSshAsync(id)).Keys[0].Fingerprint);
        Assert.Equal(2, f.Requests("GET", "/ssh$").Count);
        SandboxSsh removed = await c.Sandboxes.RemoveSshKeyAsync(id, k.Fingerprint);
        // the fingerprint's + and / are sent escaped, so they arrive as they are
        Assert.Equal(k.Fingerprint, f.Last().Query["fingerprint"]);
        Assert.Empty(removed.Keys);
        await c.Sandboxes.AddSshKeyAsync(id, Key);
        SandboxSsh none = await c.Sandboxes.RemoveAllSshKeysAsync(id);
        Assert.Equal("true", f.Last().Query["all"]);
        Assert.Equal((SshServerStates.Stopped, 0), (none.Server, none.Keys.Count));
    }

    [Fact]
    public async Task AChangeOfKeysThatAnswers202IsWaitedOnThroughItsRequest()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingSshChange = 1;
        Assert.Single((await c.Sandboxes.AddSshKeyAsync(id, Key)).Keys);
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-ssh-keys-" + id + "$").Count);
        f.PendingSshChange = 1;
        Started<SandboxSsh> s = await c.Sandboxes.StartRemoveAllSshKeysAsync(id);
        Assert.Equal("sandbox-ssh-revoke-" + id, s.Pending!.WorkflowId);
        Assert.Equal(RequestKind.SshKeys, SandboxService.RequestKindOf(s.Pending.WorkflowId));
        Assert.Equal(RequestKind.SshKeys, SandboxService.RequestKindOf("sandbox-ssh-keys-" + id));
        Assert.Equal(TimeSpan.FromMinutes(170), SandboxService.RequestLimits[RequestKind.SshKeys]);
        RequestState st = await c.Sandboxes.WaitForRequestAsync(s.Pending.WorkflowId);
        Assert.Equal((true, RequestKind.SshKeys, 0), (st.Done, st.Kind, st.Ssh!.Keys.Count));
        // one change of the keys at a time: the error carries the one under way
        f.PendingSshChange = 2;
        await c.Sandboxes.StartAddSshKeyAsync(id, Key);
        ReduException busy = await TestClient.Fails(() => c.Sandboxes.AddSshKeyAsync(id, Key));
        Assert.Equal((SandboxErrorCodes.SshKeysBusy, "sandbox-ssh-keys-" + id), (busy.Code, busy.WorkflowId));
    }

    [Fact]
    public async Task AKeyReduRefusesIsNotEchoed()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.AddSshKeyAsync(id, "-----BEGIN OPENSSH PRIVATE KEY----- abc"));
        Assert.Equal("validation_error", e.Code);
        Assert.DoesNotContain("PRIVATE KEY", Text(e));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.AddSshKeyAsync(id, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.RemoveSshKeyAsync(id, ""));
        f.NextSshFailure = FakeRedu.SshUnsupported;
        Assert.Equal(SandboxErrorCodes.SshUnsupported, (await TestClient.Fails(() => c.Sandboxes.AddSshKeyAsync(id, Key))).Code);
    }

    [Fact]
    public async Task OpenSshAnswersTheUrlTheOneTimeTokenAndAReadyCommandAndNeverPrintsTheToken()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        SshSession o = await c.Sandboxes.OpenSshAsync(id, 600);
        Assert.Equal("{\"idle_timeout_s\":600}", LastBody(f, "POST", "/ssh$"));
        Assert.Equal((TerminalKinds.Websocket, f.SessionTokens.Last(), 600, 2, "root"), (o.Kind, o.Token, o.IdleTimeoutS, o.Subprotocols.Count, o.User));
        Assert.Contains(o.Token, o.Ssh);
        Assert.NotEmpty(o.KnownHosts);
        Assert.StartsWith("wss://", o.Url);
        Assert.DoesNotContain(o.Token, o.ToString());
        Assert.Contains("(hidden)", o.ToString());
        Assert.Contains(o.Url, o.ToString());
        Assert.Null(f.Requests("POST", "/ssh$").Last().Header("Idempotency-Key"));
        await c.Sandboxes.OpenSshAsync(id);
        Assert.Empty(f.Requests("POST", "/ssh$").Last().Raw);
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.OpenSshAsync(id, 30))).Code);
    }

    [Fact]
    public async Task OpenSshAsksAgainOnA202UpToItsAttemptsAndStartOpenSshHandsItBack()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingSessions = 1;
        SshSession o = await c.Sandboxes.OpenSshAsync(id);
        Assert.Equal(f.SessionTokens.Last(), o.Token);
        Assert.Equal(2, f.Requests("POST", "/ssh$").Count);
        Assert.Equal(3, SandboxService.SessionOpenAttempts);
        f.PendingSessions = SandboxService.SessionOpenAttempts;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenSshAsync(id));
        Assert.Equal((202, ReduErrorCodes.StillPending), (e.Status, e.Code));
        Assert.StartsWith("sandbox-stream-ssh-" + id, e.WorkflowId);
        Assert.NotNull(e.Hint);
        Assert.Equal(2 + SandboxService.SessionOpenAttempts, f.Requests("POST", "/ssh$").Count);
        f.PendingSessions = 1;
        Started<SshSession> s = await c.Sandboxes.StartOpenSshAsync(id);
        Assert.Equal("pending", s.Pending!.Status);
        Assert.StartsWith("sandbox-stream-ssh-", s.Pending.WorkflowId);
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf(s.Pending.WorkflowId));
    }

    [Fact]
    public async Task AnSshAnswerThisClientDoesNotKnowNeverCarriesTheTokenIntoTheError()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Inject(new Injection { Method = "POST", Path = new Regex("/ssh$"), Respond = Reply.Json(200, new JsonObject { ["token"] = "tok-should-not-leak" }) });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenSshAsync(id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        Assert.Null(e.Details);
        Assert.DoesNotContain("tok-should-not-leak", Text(e));
        // a 201 that is no websocket session is not taken for one either
        f.Inject(new Injection { Method = "POST", Path = new Regex("/ssh$"), Respond = Reply.Json(201, new JsonObject { ["kind"] = "web", ["url"] = "https://x", ["token"] = "tok-should-not-leak" }) });
        e = await TestClient.Fails(() => c.Sandboxes.OpenSshAsync(id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        Assert.DoesNotContain("tok-should-not-leak", Text(e));
    }

    [Fact]
    public async Task AKeyNeedsItsOwnSshScopes()
    {
        using var f = new FakeRedu { Streams = true };
        string id = f.AddSandbox().Id;
        using ReduClient keys = TestClient.Of(f, key: FakeRedu.KeySsh);
        Assert.Single((await keys.Sandboxes.AddSshKeyAsync(id, Key)).Keys);
        ReduException e = await TestClient.Fails(() => keys.Sandboxes.OpenSshAsync(id));
        Assert.Equal((403, "insufficient_scope"), (e.Status, e.Code));
        Assert.Equal("sandbox:ssh_connect", e.Details!.Value.GetProperty("required_scope").GetString());
        Assert.Single(f.Requests("POST", "/ssh$"));
        using ReduClient connect = TestClient.Of(f, key: FakeRedu.KeySshConnect);
        SshSession once = await connect.Sandboxes.OpenSshAsync(id);
        Assert.Equal(f.SessionTokens.Last(), once.Token);
        e = await TestClient.Fails(() => connect.Sandboxes.AddSshKeyAsync(id, Key));
        Assert.Equal("sandbox:ssh", e.Details!.Value.GetProperty("required_scope").GetString());
        e = await TestClient.Fails(() => connect.Sandboxes.RemoveAllSshKeysAsync(id));
        Assert.Equal("insufficient_scope", e.Code);
    }

    // -- the terminal over the platform's websocket ---------------------------------------------------------------------

    [Fact]
    public async Task AnyLiveSandboxGetsAWebsocketTerminalWithItsSizeAndIdleTimeout()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id; // private: no Public
        IOpenedTerminal opened = await c.Sandboxes.OpenTerminalAsync(id, new TerminalInput { Cols = 120, Rows = 40, IdleTimeoutS = 300 });
        Assert.Equal("{\"cols\":120,\"rows\":40,\"idle_timeout_s\":300}", LastBody(f, "POST", "/terminal$"));
        TerminalSession t = Assert.IsType<TerminalSession>(opened);
        Assert.Equal((TerminalKinds.Websocket, f.SessionTokens.Last(), 300), (opened.Kind, t.Token, t.IdleTimeoutS));
        Assert.StartsWith("wss://", opened.Url);
        Assert.NotNull(opened.Note);
        Assert.Same(t, opened.AsSession());
        Assert.Null(opened.AsWeb());
        Assert.DoesNotContain(t.Token, t.ToString());
        Assert.Equal(1, f.OpenSessions(id, "terminal"));
        TerminalClosed closed = await c.Sandboxes.CloseTerminalAsync(id);
        Assert.Equal((PlatformTerminalStates.Ended, (int?)1), (closed.PlatformTerminals, closed.PlatformTerminalsEnded));
        Assert.NotNull(closed.PlatformTerminalsNote);
        Assert.Equal(0, f.OpenSessions(id, "terminal"));
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.OpenTerminalAsync(id, new TerminalInput { Cols = 0 }))).Code);
    }

    [Fact]
    public async Task AWebsocketTerminalThatAnswers202IsOpenedAgain()
    {
        using var f = new FakeRedu { Streams = true };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingSessions = 2;
        Assert.IsType<TerminalSession>(await c.Sandboxes.OpenTerminalAsync(id));
        Assert.Equal(3, f.Requests("POST", "/terminal$").Count);
        Assert.Empty(f.Requests("POST", "/terminal$").Last().Raw);
        f.PendingSessions = 1;
        Started<IOpenedTerminal> s = await c.Sandboxes.StartOpenTerminalAsync(id);
        Assert.StartsWith("sandbox-stream-terminal-", s.Pending!.WorkflowId);
        Assert.Null(s.Pending.Password);
        Assert.Null(s.Pending.Kind);
        f.PendingSessions = SandboxService.SessionOpenAttempts;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenTerminalAsync(id));
        Assert.Equal((202, ReduErrorCodes.StillPending), (e.Status, e.Code));
        Assert.StartsWith("sandbox-stream-terminal-", e.WorkflowId);
    }

    [Fact]
    public async Task WithoutItAPublicSandboxStillGetsTheWebTerminal()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox(edit: s => s["public"] = true).Id;
        IOpenedTerminal opened = await c.Sandboxes.OpenTerminalAsync(id, new TerminalInput { Cols = 100 });
        Terminal t = Assert.IsType<Terminal>(opened);
        Assert.Equal((TerminalKinds.Web, f.Passwords.Last()), (opened.Kind, t.Password));
        Assert.Same(t, opened.AsWeb());
        Assert.Null(opened.AsSession());
        TerminalClosed closed = await c.Sandboxes.CloseTerminalAsync(id);
        Assert.Equal((TerminalStates.Stopped, PlatformTerminalStates.NotClosed), (closed.Terminal, closed.PlatformTerminals));
        Assert.Null(closed.PlatformTerminalsEnded);
        // the web terminal's 202: the password now, the URL at the request's end
        f.PendingTerminalOpen = 1;
        Terminal t2 = Assert.IsType<Terminal>(await c.Sandboxes.OpenTerminalAsync(id));
        Assert.Equal(f.Passwords.Last(), t2.Password);
        Assert.Equal(2, f.Requests("POST", "/terminal$").Count); // the web terminal's 202 is waited on, never opened again
    }

    // -- requests, error codes and prints -------------------------------------------------------------------------------

    [Fact]
    public void ReduOwn5xxCodesOfTheseRoutesAreItsAnswers()
    {
        foreach (string code in new[] { "idle_pause_outcome_unknown", "usage_not_current", "secrets_failed", "secrets_outcome_unknown", "ssh_failed", "ssh_outcome_unknown", "command_stop_unconfirmed" })
        {
            Assert.Contains(code, SandboxService.SandboxAnswerCodes);
            Assert.False(SandboxService.IsNoAnswer(new ReduException(502, code, "redu's answer")));
        }
    }

    [Fact]
    public async Task ABuildsRateLimitIsNotRedusRateLimitAndIsNeverSentAgain()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        f.NextBuildFailure = FakeRedu.TemplateBuildRateLimited;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "r", Image = "python:3.12" }));
        Assert.Equal((429, SandboxErrorCodes.TemplateBuildRateLimited), (e.Status, e.Code));
        Assert.Single(f.Requests("POST", "/templates/builds$"));
        Assert.Empty(await c.Sandboxes.ListTemplateBuildsAsync());
    }

    [Fact]
    public void TheNewRequestKindsByTheirWholeShape()
    {
        Assert.Equal(RequestKind.Lifecycle, SandboxService.RequestKindOf("sandbox-lifecycle-" + U));
        Assert.Equal(RequestKind.Secrets, SandboxService.RequestKindOf("SANDBOX-SECRETS-" + U));
        Assert.Equal(RequestKind.TemplateBuild, SandboxService.RequestKindOf("sandbox-template-build-" + U));
        Assert.Equal(RequestKind.DeleteTemplate, SandboxService.RequestKindOf("sandbox-template-delete-" + U + "-" + U));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-template-delete-" + U));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-template-build-delete-" + U + "-" + U));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-stream-terminal-" + U + "-" + U));
        // the kinds that were there before keep theirs
        Assert.Equal(RequestKind.ChangeEgress, SandboxService.RequestKindOf("sandbox-egress-rules-" + U));
        Assert.Equal(RequestKind.TakeSnapshot, SandboxService.RequestKindOf("sandbox-snapshot-" + U));
    }

    [Fact]
    public void PrintsNeverShowATokenAPasswordOrASecret()
    {
        var input = new TemplateBuildInput { Name = "n", Image = "i", RegistryAuth = new RegistryAuth { Username = "acme", Password = "registry-pw" } };
        Assert.DoesNotContain("registry-pw", input.ToString());
        Assert.Contains("acme", input.ToString());
        Assert.DoesNotContain("registry-pw", input.RegistryAuth.ToString());
        var session = new TerminalSession { Url = "wss://x", Token = "tok-1", Subprotocols = new[] { "p", "fake.token.tok-1" } };
        Assert.DoesNotContain("tok-1", session.ToString());
        var ssh = new SshSession { Url = "wss://x", Token = "tok-2", Ssh = "ssh -o ProxyCommand=\"... tok-2\"" };
        Assert.DoesNotContain("tok-2", ssh.ToString());
        Assert.Contains("wss://x", ssh.ToString());
        var pending = new PendingRequest { Status = "pending", WorkflowId = "w", Kind = TerminalKinds.Web, Password = "pw-3" };
        Assert.DoesNotContain("pw-3", pending.ToString());
        Assert.Contains("web", pending.ToString());
        // two sessions with the same fields are equal, as records are
        Assert.Equal(session, session with { });
    }
}
