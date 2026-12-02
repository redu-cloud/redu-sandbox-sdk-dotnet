using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// A change of a running sandbox's egress rules, volumes at create, each sandbox's own resize range, and the storage
// prices of templates and snapshots (the API of 21 Nov 2026, the API of 21 Nov 2026).
public class EgressVolumesTests
{
    private static readonly Regex EgressPath = new("^/v1/sandboxes/[0-9a-f-]{36}/egress$");
    private const string V1 = "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c01";
    private const string V2 = "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c02";

    private static EgressPolicy Policy() => EgressPolicy.DenyByDefault(EgressRule.AllowHosts("pypi.org").OnPorts(443));

    private static JsonNode? LastBody(FakeRedu f, string method, string path) => f.Requests(method, path).Last().Body;

    private static Reply Envelope(int status, string code, string message) =>
        Reply.Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    // -- a change of egress rules ---------------------------------------------------------------------------------

    [Fact]
    public async Task AChangeReplacesTheRulesAndEveryReadShowsThem()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.ConnectionsClosed = 3;
        EgressChange ch = await c.Sandboxes.ChangeEgressAsync(id, Policy());
        Assert.Equal("{\"default_action\":\"deny\",\"rules\":[{\"action\":\"allow\",\"hosts\":[\"pypi.org\"],\"ports\":[443]}]}",
            LastBody(f, "PUT", "/egress$")!.ToJsonString());
        Assert.Equal((id, EgressActions.Deny, 1, (int?)3), (ch.Id, ch.Egress!.DefaultAction, ch.Egress.Rules.Count, ch.ConnectionsClosed));
        Assert.NotNull(ch.Egress.UpdatedAt);
        SandboxEgress g = (await c.Sandboxes.GetAsync(id)).Egress!;
        Assert.Equal(EgressActions.Deny, g.DefaultAction);
        Assert.Equal(new[] { "pypi.org" }, g.Rules[0].Hosts);
        // AllowByDefault with no rules removes every rule
        ch = await c.Sandboxes.ChangeEgressAsync(id, EgressPolicy.AllowByDefault());
        Assert.Equal("{\"default_action\":\"allow\",\"rules\":[]}", LastBody(f, "PUT", "/egress$")!.ToJsonString());
        Assert.True(ch.Egress!.AllowsAll);
        Assert.True((await c.Sandboxes.GetAsync(id)).Egress!.AllowsAll);
        // a sandbox's rules, read, can be sent back as they are
        string other = f.AddSandbox().Id;
        await c.Sandboxes.ChangeEgressAsync(other, Policy());
        await c.Sandboxes.ChangeEgressAsync(id, (await c.Sandboxes.GetAsync(other)).Egress!);
        Assert.Equal(EgressActions.Deny, (await c.Sandboxes.GetAsync(id)).Egress!.DefaultAction);
    }

    [Fact]
    public async Task WhatTheClientRefusesBeforeSendingAndWhatReduRefuses()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        await Assert.ThrowsAsync<ArgumentNullException>(() => c.Sandboxes.ChangeEgressAsync(id, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.ChangeEgressAsync("", Policy()));
        Assert.Empty(f.Requests("PUT", "/egress$"));
        // the body is the policy itself: a field's path has no "egress" in front
        var both = EgressPolicy.DenyByDefault(new EgressRule { Action = EgressActions.Allow, Hosts = new[] { "a.example" }, Cidrs = new[] { "192.0.2.0/24" } });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, both));
        Assert.Equal("validation_error", e.Code);
        Assert.Equal("rules", e.Details!.Value[0].GetProperty("path")[0].GetString());
        f.Inject(new Injection { Method = "PUT", Path = EgressPath, Respond = Envelope(400, "egress_rules_refused", "These egress rules were refused as written. Nothing changed.") });
        e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, Policy()));
        Assert.Equal((400, SandboxErrorCodes.EgressRulesRefused), (e.Status, e.Code));
        Assert.Equal(EgressActions.Allow, (await c.Sandboxes.GetAsync(id)).Egress!.DefaultAction);
    }

    [Fact]
    public async Task A202IsFollowedThroughTheRequest()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.PendingEgress = 2;
        Assert.Equal(EgressActions.Deny, (await c.Sandboxes.ChangeEgressAsync(id, Policy())).Egress!.DefaultAction);
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-egress-rules-" + id + "$").Count);
        Assert.Single(f.Requests("PUT", "/egress$"));
        Assert.Equal(RequestKind.ChangeEgress, SandboxService.RequestKindOf("sandbox-egress-rules-" + id));
        Assert.Equal(TimeSpan.FromMinutes(15), SandboxService.RequestLimits[RequestKind.ChangeEgress]);

        f.PendingEgress = 1;
        Started<EgressChange> s = await c.Sandboxes.StartChangeEgressAsync(id, Policy());
        Assert.False(s.IsDone);
        Assert.Equal("sandbox-egress-rules-" + id, s.Pending!.WorkflowId);
        Assert.False((await c.Sandboxes.GetRequestAsync(s.Pending.WorkflowId)).Done);
        RequestState st = await c.Sandboxes.GetRequestAsync(s.Pending.WorkflowId);
        Assert.True(st.Done);
        Assert.Equal(RequestKind.ChangeEgress, st.Kind);
        Assert.Equal(EgressActions.Deny, st.Egress!.Egress!.DefaultAction);
        Assert.Null(st.Sandbox);
    }

    [Fact]
    public async Task EgressChangeUnavailableAndBusy()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.EgressChangeOffered = false;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, Policy()));
        Assert.Equal((409, SandboxErrorCodes.EgressChangeUnavailable), (e.Status, e.Code));
        Assert.Contains("create a sandbox with them", e.Hint);
        // after a 202, the failure is how the request ended, with its workflow id
        f.PendingEgress = 1;
        e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, Policy()));
        Assert.Equal((SandboxErrorCodes.EgressChangeUnavailable, "sandbox-egress-rules-" + id), (e.Code, e.WorkflowId));
        f.EgressChangeOffered = true;
        f.PendingEgress = 5;
        await c.Sandboxes.StartChangeEgressAsync(id, Policy());
        e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, EgressPolicy.AllowByDefault()));
        Assert.Equal((SandboxErrorCodes.EgressChangeBusy, "sandbox-egress-rules-" + id), (e.Code, e.WorkflowId));
    }

    [Fact]
    public async Task ALostOutcomeIsThrownAndNeverSentAgain()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        f.Inject(new Injection { Method = "PUT", Path = EgressPath, Respond = Envelope(502, "egress_change_outcome_unknown", "The egress rules may have been changed, but the answer was lost.") });
        Assert.Equal(SandboxErrorCodes.EgressChangeOutcomeUnknown, (await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, Policy()))).Code);
        Assert.Single(f.Requests("PUT", "/egress$"));
        // no answer at all is not sent again either
        f.Inject(new Injection { Method = "PUT", Path = EgressPath, Drop = true });
        Assert.Equal(ReduErrorCodes.NetworkError, (await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(id, Policy()))).Code);
        Assert.Equal(2, f.Requests("PUT", "/egress$").Count);
    }

    [Fact]
    public async Task ASuspendedAnUnknownAndAnotherAccountsSandbox()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string suspended = f.AddSandbox("p1", s => s["status"] = "suspended").Id;
        Assert.Equal("sandbox_suspended", (await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(suspended, Policy()))).Code);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync("00000000-0000-4000-8000-000000000000", Policy()));
        Assert.Equal((404, "sandbox_not_found"), (e.Status, e.Code));
        string theirs = f.AddSandbox("p2").Id;
        Assert.Equal(404, (await TestClient.Fails(() => c.Sandboxes.ChangeEgressAsync(theirs, Policy()))).Status);
    }

    [Fact]
    public void TheNewCodesAreRedusAnswers()
    {
        string[] codes =
        {
            SandboxErrorCodes.EgressChangeUnavailable, SandboxErrorCodes.EgressChangeUnsupported, SandboxErrorCodes.EgressChangeBusy,
            SandboxErrorCodes.EgressChangeOutcomeUnknown, SandboxErrorCodes.EgressNotFiltered, SandboxErrorCodes.EgressRulesRefused,
            SandboxErrorCodes.SandboxChanging, SandboxErrorCodes.VolumeNotFound, SandboxErrorCodes.VolumeInUse,
            SandboxErrorCodes.VolumeNotAvailable, SandboxErrorCodes.VolumeUnsupported, SandboxErrorCodes.TooManyVolumes,
            SandboxErrorCodes.VolumesUnavailable, SandboxErrorCodes.VolumeAttachFailed, SandboxErrorCodes.SandboxHasVolumes,
        };
        foreach (string code in codes)
        {
            Assert.Contains(code, SandboxService.SandboxAnswerCodes);
        }
    }

    // -- volumes at create ----------------------------------------------------------------------------------------

    private static List<(string, string?, string)> Vols(Sandbox sb) => sb.Volumes.Select(v => (v.VolumeId, v.MountPath, v.Status)).ToList();

    [Fact]
    public async Task ACreateSendsItsVolumesAndEveryReadShowsThem()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Volumes = new List<VolumeMount> { new() { Id = V1, MountPath = "/work" }, new() { Id = V2 } },
        });
        Assert.Equal("[{\"id\":\"" + V1 + "\",\"mount_path\":\"/work\"},{\"id\":\"" + V2 + "\"}]",
            LastBody(f, "POST", "^/v1/sandboxes$")!["volumes"]!.ToJsonString());
        var want = new List<(string, string?, string)> { (V1, "/work", "attached"), (V2, "/mnt/volumes/" + V2, "attached") };
        Assert.Equal(want, Vols(sb));
        Assert.Equal(want, Vols(await c.Sandboxes.GetAsync(sb.Id)));
        // none: nothing sent, and an empty list
        Sandbox t = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.False(LastBody(f, "POST", "^/v1/sandboxes$")!.AsObject().ContainsKey("volumes"));
        Assert.Empty(t.Volumes);
        // Format is sent only when set
        await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Volumes = new List<VolumeMount> { new() { Id = V1, Format = false } } });
        Assert.Equal("[{\"id\":\"" + V1 + "\",\"format\":false}]", LastBody(f, "POST", "^/v1/sandboxes$")!["volumes"]!.ToJsonString());
    }

    [Fact]
    public async Task WhatTheClientRefusesBeforeSendingAVolume()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string snap = f.AddSnapshot().Id;
        ArgumentException e = await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Snapshot = snap,
            Volumes = new List<VolumeMount> { new() { Id = V1 } },
        }));
        Assert.Contains("from a template", e.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Volumes = new List<VolumeMount> { new() } }));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Volumes = new List<VolumeMount> { null! } }));
        Assert.Empty(f.Requests("POST", "^/v1/sandboxes$"));
    }

    [Fact]
    public async Task TheVolumeBoundsAndRefusalsAreRedus()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Assert.Equal(2, SandboxService.VolumesMax);
        CreateSandboxInput With(params string[] ids) => new() { Template = "ubuntu-node", Volumes = ids.Select(i => new VolumeMount { Id = i }).ToList() };
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(V1, V2, "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c03")));
        Assert.Equal("validation_error", e.Code);
        Assert.Equal("volumes", e.Details!.Value[0].GetProperty("path")[0].GetString());
        e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(V1, V1.ToUpperInvariant())));
        Assert.Equal("Each volume may be given once", e.Message);
        e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(FakeRedu.MissingVolume)));
        Assert.Equal((404, SandboxErrorCodes.VolumeNotFound), (e.Status, e.Code));
        e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(FakeRedu.BusyVolume)));
        Assert.Equal((409, SandboxErrorCodes.VolumeInUse), (e.Status, e.Code));
        f.VolumesOffered = false;
        e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(V1)));
        Assert.Equal((409, SandboxErrorCodes.VolumesUnavailable), (e.Status, e.Code));
        f.Inject(new Injection { Method = "POST", Path = new Regex("^/v1/sandboxes$"), Respond = Envelope(502, "volume_attach_failed", "The volumes could not be attached to the new sandbox, so no sandbox was made.") });
        e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(With(V1)));
        Assert.Equal((502, SandboxErrorCodes.VolumeAttachFailed), (e.Status, e.Code));
        Assert.Equal(6, f.Requests("POST", "^/v1/sandboxes$").Count);
    }

    // -- resize range and prices ----------------------------------------------------------------------------------

    [Fact]
    public async Task EveryReadShowsTheSandboxsOwnResizeRange()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", MemoryMb = 1024 });
        SandboxResizeRange r = sb.ResizeRange!;
        Assert.Equal(new SandboxResizeRange { MinVcpus = 1, MaxVcpus = 4, MinMemoryMb = 256, MaxMemoryMb = 4096, MemoryStepMb = 2 }, r);
        Assert.Equal(r, (await c.Sandboxes.GetAsync(sb.Id)).ResizeRange);
        Assert.True(r.Allows(2, 2048));
        Assert.True(r.Allows(memoryMb: 258));
        Assert.False(r.Allows(memoryMb: 257));
        Assert.False(r.Allows(vcpus: 5));
        Assert.False(r.Allows(memoryMb: 8192));
        // a resize answers it too, and one outside it is redu's to refuse
        Assert.Equal(r, (await c.Sandboxes.ResizeAsync(sb.Id, new ResizeInput { Vcpus = 2 })).ResizeRange);
        Assert.Equal(SandboxErrorCodes.ResizeOutOfRange, (await TestClient.Fails(() => c.Sandboxes.ResizeAsync(sb.Id, new ResizeInput { MemoryMb = 8192 }))).Code);
    }

    [Fact]
    public async Task AnExplicitNullRangeReadsNull()
    {
        // null: the sandbox service reports that this sandbox cannot be resized; absent: it reported nothing
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox("p1", s => s["resize_range"] = null).Id;
        Assert.True(f.RowOf(id).Sb.ContainsKey("resize_range")); // answered as null
        Assert.Null((await c.Sandboxes.GetAsync(id)).ResizeRange);
        Assert.Null(JsonSerializer.Deserialize<Sandbox>("{\"id\":\"x\",\"resize_range\":null}")!.ResizeRange);
    }

    [Fact]
    public async Task NoRangeOrAPartialOneIsNull()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Assert.Null((await c.Sandboxes.GetAsync(f.AddSandbox().Id)).ResizeRange);
        const string part = "{\"id\":\"x\",\"resize_range\":{\"min_vcpus\":1,\"max_vcpus\":4,\"min_memory_mb\":256,\"max_memory_mb\":4096";
        Assert.Null(JsonSerializer.Deserialize<Sandbox>(part + "}}")!.ResizeRange);
        Assert.Null(JsonSerializer.Deserialize<Sandbox>(part + ",\"memory_step_mb\":2.5}}")!.ResizeRange);
        Assert.Equal(2, JsonSerializer.Deserialize<Sandbox>(part + ",\"memory_step_mb\":2}}")!.ResizeRange!.MemoryStepMb);
    }

    [Fact]
    public async Task ATemplatesPriceShowsWhatAPausedOrSuspendedSandboxCosts()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        SandboxPrice p = (await c.Sandboxes.TemplatesAsync())[0].Price!;
        Assert.Equal((0.07m, 0.000096m, 0.07m), (p.StoragePerGbMonth, p.PausedOrSuspendedPerHour, p.PausedOrSuspendedPerMonth));
        // an API from before storage was priced: null
        SandboxPrice old = JsonSerializer.Deserialize<SandboxPrice>("{\"currency\":\"GBP\",\"cpu_per_vcpu_hour_busy\":0.038}")!;
        Assert.Null(old.StoragePerGbMonth);
        Assert.Null(old.PausedOrSuspendedPerMonth);
    }

    [Fact]
    public async Task ASnapshotCarriesItsPrice()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        SandboxSnapshot snap = await c.Sandboxes.TakeSnapshotAsync(id);
        Assert.Equal(("GBP", 0.07m, (decimal?)0.35m), (snap.Price!.Currency, snap.Price.PerGbMonth, snap.Price.PerMonth));
        Assert.Equal(0.35m, (await c.Sandboxes.ListSnapshotsAsync())[0].Price!.PerMonth);
        Assert.Equal(0.35m, (await c.Sandboxes.GetSnapshotAsync(snap.Id)).Price!.PerMonth);
        SandboxSnapshot unknown = JsonSerializer.Deserialize<SandboxSnapshot>("{\"id\":\"s\",\"price\":{\"currency\":\"GBP\",\"per_gb_month\":0.07,\"per_month\":null}}")!;
        Assert.Null(unknown.Price!.PerMonth);
        Assert.Null(JsonSerializer.Deserialize<SandboxSnapshot>("{\"id\":\"s\"}")!.Price);
    }
}
