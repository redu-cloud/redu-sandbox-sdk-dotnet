using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

// The API of 1 Dec 2026, against the fake redu: a sandbox with no end (timeout_s 0 at a create or
// an extend), the account's own longest life, the free sandbox, and the limits that say them. The client caps no
// lifetime and refuses no 0: redu does.
public class NoEndFreeSandboxTests
{
    /// <summary>A volume of p1's, as the README's example names one.</summary>
    private const string Volume = "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c01";

    /// <summary>The field of a validation_error's first issue.</summary>
    private static string IssueField(ReduException e)
    {
        Assert.Equal("validation_error", e.Code);
        Assert.True(e.Details.HasValue, "a validation error carries its issues");
        return e.Details!.Value[0].GetProperty("path")[0].GetString()!;
    }

    private static JsonObject LastBody(FakeRedu f, string method, string path) => (JsonObject)f.Requests(method, path).Last().Body!;

    private static CreateSandboxInput Node(int? timeoutS = null, bool? free = null) =>
        new() { Template = "ubuntu-node", TimeoutS = timeoutS, Free = free };

    // -- no end at a create -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ACreateWithNoEndSendsZeroAndEveryReadShowsNoEnd()
    {
        Assert.Equal(0, SandboxService.NoEnd);
        using var f = new FakeRedu { MaxLifetimeDays = 0 };
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd));
        Assert.Equal("{\"template\":\"ubuntu-node\",\"timeout_s\":0}", f.Last().Text);
        Assert.Null(sb.ExpiresAt);
        Assert.Null(sb.MaxExpiresAt);
        Sandbox read = await c.Sandboxes.GetAsync(sb.Id);
        Assert.Null(read.ExpiresAt);
        Assert.Null(read.MaxExpiresAt);
        Assert.Contains(await c.Sandboxes.ListAsync(), x => x.Id == sb.Id && x.ExpiresAt is null);
        SandboxLifecycle l = await c.Sandboxes.GetLifecycleAsync(sb.Id);
        Assert.Null(l.ExpiresAt);
        Assert.Null(l.MaxExpiresAt);
        Assert.Null((await c.Sandboxes.PauseAsync(sb.Id)).ExpiresAt);
        Assert.Null((await c.Sandboxes.ResumeAsync(sb.Id)).ExpiresAt);
    }

    [Fact]
    public async Task ACreateWithNoEndThatReduRefusesIsSentAndRefusedByRedu()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        // the platform does not offer it: an issue on timeout_s, and the request was sent
        ReduException off = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd)));
        Assert.Equal(400, off.Status);
        Assert.Equal("timeout_s", IssueField(off));
        Assert.Contains("no end", off.Message);
        Assert.Single(f.Requests("POST", "^/v1/sandboxes$"));
        // offered, but the account has no card: its own code (a paid create, so not the free sandbox)
        f.MaxLifetimeDays = 0;
        f.NoCard.Add("p1");
        ReduException card = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd, free: false)));
        Assert.Equal((403, SandboxErrorCodes.NoEndNeedsCard), (card.Status, card.Code));
        Assert.Equal("no_end_needs_card", SandboxErrorCodes.NoEndNeedsCard);
        // with a card, but with volumes: never no end
        f.NoCard.Clear();
        ReduException vols = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            TimeoutS = SandboxService.NoEnd,
            Volumes = new List<VolumeMount> { new() { Id = Volume } },
        }));
        Assert.Equal("timeout_s", IssueField(vols));
        Assert.Contains("volumes", vols.Message);
        Assert.Equal(3, f.Requests("POST", "^/v1/sandboxes$").Count);
        Assert.Empty(await c.Sandboxes.ListAsync());
    }

    [Fact]
    public async Task NoEndUnavailableIsRedusAnswerAtOnceAndTheCreateIsNotSentAgain()
    {
        using var f = new FakeRedu { MaxLifetimeDays = 0, NoEndUnavailableNext = true };
        using ReduClient c = TestClient.Of(f);
        ReduException now = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd)));
        Assert.Equal((503, SandboxErrorCodes.NoEndUnavailable), (now.Status, now.Code));
        Assert.Single(f.Requests("POST", "^/v1/sandboxes$"));
        // at the end of a request that answered 202: one read that runs, one that ends it, never a wait to its end
        f.NoEndUnavailableNext = true;
        f.PendingCreate = 1;
        ReduException later = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd),
            new CreateOptions { WaitTimeout = TimeSpan.FromSeconds(5) }));
        Assert.Equal((503, SandboxErrorCodes.NoEndUnavailable), (later.Status, later.Code));
        Assert.StartsWith("sandbox-create-", later.WorkflowId);
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-create-").Count);
        Assert.Equal(2, f.Requests("POST", "^/v1/sandboxes$").Count);
        Assert.Empty(await c.Sandboxes.ListAsync());
    }

    [Fact]
    public void EveryNewCodeIsOneOfRedusAnswersSoA5xxWithItIsNotALostAnswer()
    {
        string[] codes =
        {
            SandboxErrorCodes.NoEndNeedsCard, SandboxErrorCodes.NoEndUnavailable, SandboxErrorCodes.FreeSandboxOptions,
            SandboxErrorCodes.FreeSandboxMcpOnly, SandboxErrorCodes.FreeSandboxExists, SandboxErrorCodes.FreeSandboxCreating,
            SandboxErrorCodes.FreeSandboxHoursUsed, SandboxErrorCodes.FreeSandboxSize, SandboxErrorCodes.FreeSandboxUnavailable,
        };
        Assert.Equal(new[]
        {
            "no_end_needs_card", "no_end_unavailable", "free_sandbox_options", "free_sandbox_mcp_only", "free_sandbox_exists",
            "free_sandbox_creating", "free_sandbox_hours_used", "free_sandbox_size", "free_sandbox_unavailable",
        }, codes);
        foreach (string code in codes)
        {
            Assert.Contains(code, SandboxService.SandboxAnswerCodes);
            Assert.False(SandboxService.IsNoAnswer(new ReduException(503, code, "redu's answer")));
        }
        // a known positive: a 503 without one of redu's codes is still no answer about the request
        Assert.True(SandboxService.IsNoAnswer(new ReduException(503, "service_unavailable", "a proxy's page")));
    }

    // -- the account's own longest life: the client caps none ----------------------------------------------------------

    [Fact]
    public async Task FiniteLifetimesAreSentAsGivenAndRefusedOnlyByRedu()
    {
        using var f = new FakeRedu { MaxLifetimeDays = 365 };
        using ReduClient c = TestClient.Of(f);
        Sandbox year = await c.Sandboxes.CreateAsync(Node(31536000));
        Assert.Equal(31536000, LastBody(f, "POST", "^/v1/sandboxes$")["timeout_s"]!.GetValue<int>());
        TimeSpan life = DateTimeOffset.Parse(year.ExpiresAt!, CultureInfo.InvariantCulture) - DateTimeOffset.Parse(year.CreatedAt!, CultureInfo.InvariantCulture);
        Assert.InRange(life.TotalSeconds, 31536000 - 5, 31536000 + 5);
        string hour = f.AddSandbox().Id;
        ExtendedSandbox x = await c.Sandboxes.ExtendAsync(hour, 31536000 - 3600);
        Assert.Equal(31536000 - 3600, LastBody(f, "POST", "/extend$")["timeout_s"]!.GetValue<int>());
        Assert.True(x.Extended);
        Assert.False(x.Capped);
        // an account with no card is held to 30 days, by redu
        f.NoCard.Add("p1");
        ReduException over = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(2592001, free: false)));
        Assert.Equal("timeout_s", IssueField(over));
        Assert.Contains("no card", over.Message);
        Assert.Equal(2592001, LastBody(f, "POST", "^/v1/sandboxes$")["timeout_s"]!.GetValue<int>());
        ReduException forkOver = await TestClient.Fails(() => c.Sandboxes.ForkAsync(year.Id, new ForkInput { TimeoutS = 2592001 }));
        Assert.Equal("timeout_s", IssueField(forkOver));
        Assert.Single(f.Requests("POST", "/fork$"));
        ReduException extendOver = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(hour, 2592001));
        Assert.Equal("timeout_s", IssueField(extendOver));
        Assert.Equal(2, f.Requests("POST", "/extend$").Count);
    }

    [Fact]
    public async Task AForkAndALifecycleChangeStayFiniteAndReduSaysSo()
    {
        using var f = new FakeRedu { MaxLifetimeDays = 0 };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        ReduException fork = await TestClient.Fails(() => c.Sandboxes.ForkAsync(id, new ForkInput { TimeoutS = SandboxService.NoEnd }));
        Assert.Equal("timeout_s", IssueField(fork));
        Assert.Equal(0, LastBody(f, "POST", "/fork$")["timeout_s"]!.GetValue<int>());
        ReduException life = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(id, new LifecycleInput { TimeoutS = SandboxService.NoEnd }));
        Assert.Equal("timeout_s", IssueField(life));
        Assert.Equal(0, LastBody(f, "PUT", "/lifecycle$")["timeout_s"]!.GetValue<int>());
    }

    // -- no end at an extend ------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnExtendWithNoEndTakesTheEndAwayAndALaterExtendKeepsIt()
    {
        using var f = new FakeRedu { MaxLifetimeDays = 0 };
        using ReduClient c = TestClient.Of(f);
        FakeRedu.Row s = f.AddSandbox();
        string before = (string)s.Sb["expires_at"]!;
        ExtendedSandbox x = await c.Sandboxes.ExtendAsync(s.Id, SandboxService.NoEnd);
        Assert.Equal("{\"timeout_s\":0}", f.Last().Text);
        Assert.Null(x.ExpiresAt);
        Assert.Null(x.MaxExpiresAt);
        Assert.Equal(before, x.PreviousExpiresAt);
        Assert.True(x.Extended);
        Assert.False(x.Capped);
        ExtendedSandbox again = await c.Sandboxes.ExtendAsync(s.Id, 7200);
        Assert.Null(again.ExpiresAt);
        Assert.Null(again.PreviousExpiresAt);
        Assert.False(again.Extended);
        Assert.False(again.Capped);
        // a lifecycle change keeps it too
        LifecycleChanged lc = await c.Sandboxes.SetLifecycleAsync(s.Id, new LifecycleInput { TimeoutS = 7200 });
        Assert.Null(lc.ExpiresAt);
        Assert.Null(lc.MaxExpiresAt);
        Assert.Null(lc.Changed.ExpiresAt!.From);
        Assert.Null(lc.Changed.ExpiresAt.To);
        Assert.False(lc.Changed.ExpiresAt.Extended);
    }

    [Fact]
    public async Task AnExtendWithNoEndIsRefusedForNoCardForVolumesAndWhereItIsNotOffered()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        Assert.Equal("timeout_s", IssueField(await TestClient.Fails(() => c.Sandboxes.ExtendAsync(id, SandboxService.NoEnd))));
        f.MaxLifetimeDays = 0;
        f.NoCard.Add("p1");
        ReduException card = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(id, SandboxService.NoEnd));
        Assert.Equal((403, SandboxErrorCodes.NoEndNeedsCard), (card.Status, card.Code));
        f.NoCard.Clear();
        string withVolume = f.AddSandbox(edit: x => x["volumes"] = new JsonArray
        {
            new JsonObject { ["volume_id"] = Volume, ["mount_path"] = "/work", ["status"] = "attached" },
        }).Id;
        ReduException vols = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(withVolume, SandboxService.NoEnd));
        Assert.Equal("timeout_s", IssueField(vols));
        Assert.Equal(3, f.Requests("POST", "/extend$").Count);
        Assert.NotNull((await c.Sandboxes.GetAsync(id)).ExpiresAt);
    }

    [Fact]
    public async Task AnExtendWithNoEndThatEndsInNoEndUnavailableIsThrownAtOnce()
    {
        using var f = new FakeRedu { MaxLifetimeDays = 0, NoEndUnavailableNext = true, PendingExtend = 1 };
        using ReduClient c = TestClient.Of(f);
        string id = f.AddSandbox().Id;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(id, SandboxService.NoEnd,
            new ExtendOptions { WaitTimeout = TimeSpan.FromSeconds(5) }));
        Assert.Equal((503, SandboxErrorCodes.NoEndUnavailable), (e.Status, e.Code));
        Assert.Equal(2, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-extend-").Count);
        Assert.NotNull((await c.Sandboxes.GetAsync(id)).ExpiresAt); // it keeps the end it had
    }

    // -- the free sandbox ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task FreeIsSentOnlyWhenGiven()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox plain = await c.Sandboxes.CreateAsync(Node());
        Assert.False(LastBody(f, "POST", "^/v1/sandboxes$").ContainsKey("free"));
        Assert.False(plain.Free);
        Sandbox paid = await c.Sandboxes.CreateAsync(Node(free: false));
        Assert.Equal("{\"template\":\"ubuntu-node\",\"free\":false}", f.Last().Text);
        Assert.False(paid.Free);
    }

    [Fact]
    public async Task TheFreeSandboxIsCreatedThroughTheMcpOnly()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxMcpOnly), (e.Status, e.Code));
        Assert.True(LastBody(f, "POST", "^/v1/sandboxes$")["free"]!.GetValue<bool>());
        // an account with no card asks for its free sandbox unless it says Free = false
        f.NoCard.Add("p1");
        Assert.Equal(SandboxErrorCodes.FreeSandboxMcpOnly, (await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node()))).Code);
        // options it does not take come first
        ReduException opts = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Free = true, Public = true }));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxOptions), (opts.Status, opts.Code));
        Assert.Equal(3, f.Requests("POST", "^/v1/sandboxes$").Count); // each sent once, never again by the client
        Assert.Empty(await c.Sandboxes.ListAsync());
    }

    [Fact]
    public async Task ThroughTheMcpTheFreeSandboxIsMadeOnceAndReadsFree()
    {
        using var f = new FakeRedu { ViaMcp = true };
        using ReduClient c = TestClient.Of(f);
        Sandbox free = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-python", Free = true });
        Assert.True(free.Free);
        Assert.Equal(((int?)1, (int?)1024), (free.Vcpus, free.MemoryMb)); // its size, whatever the template's own
        Assert.True((await c.Sandboxes.GetAsync(free.Id)).Free);
        ReduException exists = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxExists), (exists.Status, exists.Code));
        Assert.Contains(free.Id, exists.Hint);
        Assert.Equal(free.Id, (await c.Sandboxes.LimitsAsync()).FreeSandbox!.SandboxId);
        await c.Sandboxes.DeleteAsync(free.Id);
        // its hours used: none until the next month
        f.FreeSecondsUsed["p1"] = 50 * 3600.0;
        ReduException hours = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((402, SandboxErrorCodes.FreeSandboxHoursUsed), (hours.Status, hours.Code));
    }

    [Fact]
    public async Task ASecondFreeCreateWhileTheFirstRunsIsFreeSandboxCreating()
    {
        using var f = new FakeRedu { ViaMcp = true, PendingCreate = 2 };
        using ReduClient c = TestClient.Of(f);
        Started<Sandbox> first = await c.Sandboxes.StartCreateAsync(Node(free: true));
        Assert.NotNull(first.Pending);
        ReduException creating = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((409, SandboxErrorCodes.FreeSandboxCreating), (creating.Status, creating.Code));
        Assert.Contains(first.Pending!.WorkflowId, creating.Hint);
        Sandbox made = (await c.Sandboxes.WaitForRequestAsync(first.Pending.WorkflowId)).Sandbox!;
        Assert.True(made.Free);
        // its claim was given back with its request's end: the next free create meets the free sandbox itself
        Assert.Equal(SandboxErrorCodes.FreeSandboxExists, (await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)))).Code);
    }

    [Fact]
    public async Task TheFreeSandboxNeverHasNoEndAndLivesAtMostThirtyDays()
    {
        // a platform that offers no end, to an account with a card: still never for the free sandbox
        using var f = new FakeRedu { MaxLifetimeDays = 0, ViaMcp = true };
        using ReduClient c = TestClient.Of(f);
        ReduException atCreate = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd, free: true)));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxOptions), (atCreate.Status, atCreate.Code));
        Assert.Contains("no end", atCreate.Message);
        Assert.Equal(0, LastBody(f, "POST", "^/v1/sandboxes$")["timeout_s"]!.GetValue<int>()); // sent as given: redu refuses it
        DateTimeOffset now = DateTimeOffset.UtcNow;
        FakeRedu.Row free = f.AddFreeSandbox(edit: s =>
        {
            s["created_at"] = now.AddDays(-1).ToString("O", CultureInfo.InvariantCulture);
            s["expires_at"] = now.AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        });
        string expires = (string)free.Sb["expires_at"]!;
        ReduException atExtend = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(free.Id, SandboxService.NoEnd));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxOptions), (atExtend.Status, atExtend.Code));
        Assert.Equal(expires, (await c.Sandboxes.GetAsync(free.Id)).ExpiresAt); // nothing changed
        // a finite lifetime past its 30 days is a validation issue on timeout_s, from redu
        ReduException longer = await TestClient.Fails(() => c.Sandboxes.ExtendAsync(free.Id, 2592001));
        Assert.Equal("timeout_s", IssueField(longer));
        Assert.Contains("free sandbox", longer.Message);
        // one within them is cut at 30 days after its create, though the platform has no longest life
        ExtendedSandbox x = await c.Sandboxes.ExtendAsync(free.Id, 2592000);
        Assert.True(x.Capped);
        Assert.True(x.Extended);
        Assert.Equal(DateTimeOffset.Parse(x.CreatedAt!, CultureInfo.InvariantCulture).AddSeconds(2592000),
            DateTimeOffset.Parse(x.ExpiresAt!, CultureInfo.InvariantCulture));
        Assert.Null(x.MaxExpiresAt);
        Assert.True(x.Free);
        // a paid sandbox of the same account may have no end
        Sandbox paid = await c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd, free: false));
        Assert.Null(paid.ExpiresAt);
        Assert.False(paid.Free);
    }

    [Fact]
    public async Task TheFreeSandboxTakesNoMaxSpendAndKeepsItsSize()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        FakeRedu.Row free = f.AddFreeSandbox();
        ReduException cap = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(free.Id, new LifecycleInput { MaxSpend = 5m }));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxOptions), (cap.Status, cap.Code));
        ReduException removal = await TestClient.Fails(() => c.Sandboxes.SetLifecycleAsync(free.Id, new LifecycleInput { RemoveMaxSpend = true }));
        Assert.Equal(SandboxErrorCodes.FreeSandboxOptions, removal.Code);
        Assert.Equal("{\"max_spend\":null}", f.Last().Text); // a removal is sent, and refused by redu
        // its lifetime changes as any sandbox's, within its 30 days
        LifecycleChanged lc = await c.Sandboxes.SetLifecycleAsync(free.Id, new LifecycleInput { TimeoutS = 7200 });
        Assert.True(lc.Changed.ExpiresAt!.Extended);
        ReduException resize = await TestClient.Fails(() => c.Sandboxes.ResizeAsync(free.Id, new ResizeInput { Vcpus = 2 }));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxSize), (resize.Status, resize.Code));
        Assert.Single(f.Requests("POST", "/resize$")); // never sent again by the client
    }

    [Fact]
    public async Task AnAccountTheFreeTierRefusesGetsItsReason()
    {
        using var f = new FakeRedu { ViaMcp = true };
        f.FreeRefusals["p1"] = FakeRedu.TrialExhausted;
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((402, "trial_exhausted"), (e.Status, e.Code));
        FreeSandbox free = (await c.Sandboxes.LimitsAsync()).FreeSandbox!;
        Assert.False(free.Available);
        Assert.Equal("trial_exhausted", free.Reason!.Code);
        Assert.NotNull(free.Reason.Message);
        Assert.NotNull(free.Reason.Hint);
        f.FreeRefusals["p1"] = FakeRedu.FreeUnavailable;
        ReduException setup = await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)));
        Assert.Equal((403, SandboxErrorCodes.FreeSandboxUnavailable), (setup.Status, setup.Code));
    }

    // -- the limits ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheLimitsSayTheLongestLifeNoEndAndTheFreeSandbox()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        SandboxLimits l = await c.Sandboxes.LimitsAsync();
        Assert.Equal(2592000, l.MaxLifetimeS);
        Assert.False(l.NoEnd);
        FreeSandbox free = l.FreeSandbox!;
        Assert.True(free.Available);
        Assert.Null(free.Reason);
        Assert.Equal(new SandboxSize { Vcpus = 1, MemoryMb = 1024 }, free.Size);
        Assert.Equal(50.0, free.HoursPerMonth);
        Assert.Equal(0.0, free.HoursUsed);
        Assert.Equal(50.0, free.HoursLeft);
        Assert.Null(free.SandboxId);
        Assert.True(DateTimeOffset.Parse(free.ResetsAt!, CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow);
        Assert.Matches("^[0-9]{4}-[0-9]{2}$", free.Month);
        Assert.Contains("suspended time does not", free.Counted);
        Assert.Contains("deleted", free.AtLimit);
        Assert.Equal(2592000, free.MaxLifetimeS);
        f.MaxLifetimeDays = 0;
        f.FreeSecondsUsed["p1"] = 12.5 * 3600;
        l = await c.Sandboxes.LimitsAsync();
        Assert.Equal(31536000, l.MaxLifetimeS);
        Assert.True(l.NoEnd);
        Assert.Equal(12.5, l.FreeSandbox!.HoursUsed);
        Assert.Equal(37.5, l.FreeSandbox.HoursLeft);
        Assert.Equal(2592000, l.FreeSandbox.MaxLifetimeS); // never no end, whatever NoEnd says of the others
        // an account with no card: 30 days, never no end
        f.NoCard.Add("p1");
        l = await c.Sandboxes.LimitsAsync();
        Assert.Equal(2592000, l.MaxLifetimeS);
        Assert.False(l.NoEnd);
    }

    [Fact]
    public async Task EveryNewFieldOfTheLimitsIsOptional()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        var limitsPath = new Regex("^/v1/sandboxes/limits$");
        f.Inject(new Injection { Method = "GET", Path = limitsPath, Respond = Reply.Json(200, JsonNode.Parse("{\"limits\":{},\"used\":{},\"free_sandbox\":{}}")) });
        SandboxLimits l = await c.Sandboxes.LimitsAsync();
        Assert.Equal(new FreeSandbox(), l.FreeSandbox);
        Assert.Null(l.MaxLifetimeS);
        Assert.Null(l.NoEnd);
        f.Inject(new Injection
        {
            Method = "GET",
            Path = limitsPath,
            Respond = Reply.Json(200, JsonNode.Parse("{\"limits\":{},\"used\":{},\"max_lifetime_s\":null,\"no_end\":null,\"free_sandbox\":null}")),
        });
        l = await c.Sandboxes.LimitsAsync();
        Assert.Null(l.FreeSandbox);
        Assert.Null(l.MaxLifetimeS);
        Assert.Null(l.NoEnd);
        f.Inject(new Injection
        {
            Method = "GET",
            Path = limitsPath,
            Respond = Reply.Json(200, JsonNode.Parse("{\"limits\":{},\"used\":{},\"free_sandbox\":{\"available\":false,\"reason\":{},\"size\":{}}}")),
        });
        FreeSandbox partial = (await c.Sandboxes.LimitsAsync()).FreeSandbox!;
        Assert.False(partial.Available);
        Assert.Equal(new FreeSandboxReason(), partial.Reason);
        Assert.Equal(new SandboxSize(), partial.Size);
        Assert.Null(partial.HoursLeft);
    }

    [Fact]
    public async Task AnApiFromBeforeLeavesTheNewFieldsOutAndNothingBreaks()
    {
        using var f = new FakeRedu { Lifetimes = false };
        using ReduClient c = TestClient.Of(f);
        SandboxLimits l = await c.Sandboxes.LimitsAsync();
        Assert.Null(l.MaxLifetimeS);
        Assert.Null(l.NoEnd);
        Assert.Null(l.FreeSandbox);
        Assert.Equal(10, l.Limits.Sandboxes);
        // it refuses what it does not know, as its own validation error
        Assert.Equal("validation_error", (await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(free: true)))).Code);
        Assert.Equal("timeout_s", IssueField(await TestClient.Fails(() => c.Sandboxes.CreateAsync(Node(SandboxService.NoEnd)))));
        Sandbox sb = await c.Sandboxes.CreateAsync(Node());
        Assert.False(sb.Free);
        Assert.NotNull(sb.ExpiresAt);
    }

    [Fact]
    public async Task ALostSandboxWithNoEndReadsLostAmongTheEnded()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        f.AddEnded(edit: x => x["end_reason"] = "lost");
        EndedSandbox e = (await c.Sandboxes.ListEndedAsync()).Sandboxes.Single();
        Assert.Equal(EndReasons.Lost, e.EndReason);
        Assert.Equal("lost", EndReasons.Lost);
    }
}
