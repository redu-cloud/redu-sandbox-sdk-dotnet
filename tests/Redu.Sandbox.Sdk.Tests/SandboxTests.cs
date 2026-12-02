using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

public class SandboxTests
{
    [Fact]
    public async Task TemplatesCarryTheirSizeAndAFractionalPrice()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        IReadOnlyList<Template> t = await c.Sandboxes.TemplatesAsync();
        Assert.Equal(2, t.Count);
        Assert.Equal("ubuntu-node", t[0].Name);
        Assert.Equal(1, t[0].Vcpus);
        Assert.Equal(1024, t[0].MemoryMb);
        Assert.Equal(0.038m, t[0].Price!.CpuPerVcpuHourBusy);
        Assert.Equal(0.05m, t[0].Price!.BusyPerHour);
        Assert.Equal("GBP", t[0].Price!.Currency);

        f.SpendCaps = false;
        IReadOnlyList<Template> old = await c.Sandboxes.TemplatesAsync();
        Assert.Null(old[0].Price);
    }

    [Fact]
    public async Task APendingReadIsReadAgain()
    {
        using var f = new FakeRedu();
        f.PendingTemplates = 2;
        using ReduClient c = TestClient.Of(f);
        IReadOnlyList<Template> t = await c.Sandboxes.TemplatesAsync();
        Assert.Equal(2, t.Count);
        Assert.Equal(3, f.Requests("GET", "templates$").Count);

        f.PendingTemplates = 3;
        ReduException e = await TestClient.Fails(() => c.Sandboxes.TemplatesAsync());
        Assert.Equal(ReduErrorCodes.StillPending, e.Code);
        Assert.StartsWith("sandbox-templates-", e.WorkflowId);
    }

    [Fact]
    public async Task AReadWithNoAnswerIsReadAgain()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        f.Inject(new Injection { Method = "GET", Path = new Regex("^/v1/sandboxes/[0-9a-f-]+$"), Drop = true });
        f.Inject(new Injection { Method = "GET", Path = new Regex("^/v1/sandboxes/[0-9a-f-]+$"), Respond = Reply.Text(504, "gateway timeout") });
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.GetAsync(row.Id);
        Assert.Equal(row.Id, sb.Id);
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/[0-9a-f-]+$").Count);
    }

    [Fact]
    public async Task ListAndGetShowTheSandboxes()
    {
        using var f = new FakeRedu();
        FakeRedu.Row mine = f.AddSandbox(edit: s => { s["name"] = "build-42"; s["spend"] = 0.0123; s["max_spend"] = 2.5; });
        f.AddSandbox(project: "p2");
        using ReduClient c = TestClient.Of(f);
        IReadOnlyList<Sandbox> list = await c.Sandboxes.ListAsync();
        Sandbox only = Assert.Single(list);
        Assert.Equal(mine.Id, only.Id);
        Assert.Equal("build-42", only.Name);
        Assert.Equal(0.0123m, only.Spend);
        Assert.Equal(2.5m, only.MaxSpend);
        Assert.Null(only.SpendUpdatedAt);
        Sandbox one = await c.Sandboxes.GetAsync(mine.Id);
        Assert.Equal("running", one.Status);
        Assert.Equal("198.51.100.5", one.IpAddress);
    }

    [Fact]
    public async Task CreateSendsOnlyTheFieldsGiven()
    {
        using var f = new FakeRedu();
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Name = "build-42",
            TimeoutS = 600,
            Env = new Dictionary<string, string> { ["NODE_ENV"] = "test" },
            Public = true,
            MaxSpend = 0.25m,
        });
        Assert.Equal("build-42", sb.Name);
        Assert.True(sb.Public);
        Assert.Equal(0.25m, sb.MaxSpend);
        JsonNode body = f.Last().Body!;
        Assert.Equal("{\"template\":\"ubuntu-node\",\"name\":\"build-42\",\"timeout_s\":600,\"env\":{\"NODE_ENV\":\"test\"},\"public\":true,\"max_spend\":0.25}", body.ToJsonString());
        Assert.Null(f.Last().Header("Idempotency-Key"));

        await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.Equal("{\"template\":\"ubuntu-node\"}", f.Last().Text);

        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput()));
    }

    [Fact]
    public async Task ACreateThatAnswers202IsWaitedOn()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 2;
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.Equal("running", sb.Status);
        Assert.Equal(3, f.Requests("GET", "^/v1/sandboxes/requests/sandbox-create-").Count);
    }

    [Fact]
    public async Task StartCreateHandsThe202Back()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 1;
        using ReduClient c = TestClient.Of(f);
        Started<Sandbox> s = await c.Sandboxes.StartCreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.False(s.IsDone);
        Assert.StartsWith("sandbox-create-", s.Pending!.WorkflowId);
        Assert.Equal(RequestKind.Create, SandboxService.RequestKindOf(s.Pending.WorkflowId));
        RequestState first = await c.Sandboxes.GetRequestAsync(s.Pending.WorkflowId);
        Assert.False(first.Done);
        Assert.Contains("Still running", first.Message);
        RequestState done = await c.Sandboxes.WaitForRequestAsync(s.Pending.WorkflowId);
        Assert.True(done.Done);
        Assert.Equal(RequestKind.Create, done.Kind);
        Assert.NotNull(done.Sandbox);
    }

    [Fact]
    public async Task ACreateThatFailsIsThrownAsItEnded()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 1;
        f.NextCreateFailure = FakeRedu.Quota;
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal("quota_exceeded", e.Code);
        Assert.Equal(409, e.Status);
        Assert.StartsWith("sandbox-create-", e.WorkflowId);
    }

    [Fact]
    public async Task AWaitThatRunsOutIsAWaitTimeoutWithItsWorkflowId()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 1000;
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" },
            new CreateOptions { WaitTimeout = TimeSpan.FromMilliseconds(60) }));
        Assert.Equal(ReduErrorCodes.WaitTimeout, e.Code);
        Assert.StartsWith("sandbox-create-", e.WorkflowId);
        Assert.Contains("Do not create another sandbox", e.Hint);
        Assert.Single(f.Requests("POST", "^/v1/sandboxes$"));
    }

    [Fact]
    public async Task AWaitReadsAgainThroughLostAnswersAndOneRequestFailed()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 1;
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/requests/"), Drop = true });
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/requests/"), Respond = Reply.Text(502, "<html/>", "text/html") });
        var failed = Reply.Json(500, new JsonObject { ["error"] = new JsonObject { ["code"] = FakeRedu.RequestFailed.Code, ["message"] = FakeRedu.RequestFailed.Message } });
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/requests/"), Respond = failed });
        using ReduClient c = TestClient.Of(f);
        Sandbox sb = await c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Assert.Equal("running", sb.Status);

        // Two sandbox_request_failed in a row are the request's outcome.
        f.PendingCreate = 1;
        f.Inject(new Injection { Path = new Regex("^/v1/sandboxes/requests/"), Respond = failed, Times = 2 });
        ReduException e = await TestClient.Fails(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal("sandbox_request_failed", e.Code);
        Assert.NotNull(e.WorkflowId);
    }

    [Fact]
    public async Task ARequestOfAnotherAccountIsNotFound()
    {
        using var f = new FakeRedu();
        f.PendingCreate = 1;
        using ReduClient c = TestClient.Of(f);
        Started<Sandbox> s = await c.Sandboxes.StartCreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        using ReduClient other = TestClient.Of(f, key: FakeRedu.KeyOther);
        ReduException e = await TestClient.Fails(() => other.Sandboxes.WaitForRequestAsync(s.Pending!.WorkflowId));
        Assert.Equal("sandbox_request_not_found", e.Code);
        Assert.Equal(s.Pending!.WorkflowId, e.WorkflowId);
    }

    [Fact]
    public async Task DeleteWaitsForTheSandboxToGo()
    {
        using var f = new FakeRedu();
        FakeRedu.Row a = f.AddSandbox();
        FakeRedu.Row b = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        await c.Sandboxes.DeleteAsync(a.Id);
        Assert.True(f.RowOf(a.Id).Deleted);
        Assert.Null(f.Last().Body);

        f.PendingDelete = 2;
        PendingRequest? p = await c.Sandboxes.StartDeleteAsync(b.Id);
        Assert.NotNull(p);
        Assert.Equal(RequestKind.Delete, SandboxService.RequestKindOf(p!.WorkflowId));
        RequestState st = await c.Sandboxes.WaitForRequestAsync(p.WorkflowId);
        Assert.True(st.Done);
        Assert.True(f.RowOf(b.Id).Deleted);

        ReduException e = await TestClient.Fails(() => c.Sandboxes.DeleteAsync(b.Id));
        Assert.Equal("sandbox_not_found", e.Code);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Sandboxes.DeleteAsync(""));
    }

    [Fact]
    public async Task PublicNamesAreAddedAndRemoved()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox(edit: s => { s["public"] = true; s["dns"] = new JsonArray(); });
        using ReduClient c = TestClient.Of(f);
        PublicName n = await c.Sandboxes.AddPublicNameAsync(row.Id, new PublicNameInput { Port = 8000 });
        Assert.Equal(8000, n.Port);
        Assert.StartsWith("https://", n.Url);
        Assert.Equal("{\"port\":8000}", f.Last().Text);

        ReduException again = await TestClient.Fails(() => c.Sandboxes.AddPublicNameAsync(row.Id, new PublicNameInput { Port = 8000 }));
        Assert.Equal("port_already_named", again.Code);

        f.PendingDnsAdd = 1;
        PublicName m = await c.Sandboxes.AddPublicNameAsync(row.Id, new PublicNameInput { Port = 9000, Domain = "app.example.com" }, new CreateOptions { IdempotencyKey = "name-1" });
        Assert.Equal("app.example.com", m.Domain);
        Assert.Equal("name-1", f.Requests("POST", "/dns$").Last().Header("Idempotency-Key"));

        Sandbox sb = await c.Sandboxes.GetAsync(row.Id);
        Assert.Equal(2, sb.Dns!.Count);

        await c.Sandboxes.RemovePublicNameAsync(row.Id, n.Id);
        f.PendingDnsRemove = 1;
        PendingRequest? p = await c.Sandboxes.StartRemovePublicNameAsync(row.Id, m.Id);
        Assert.Equal(RequestKind.RemovePublicName, SandboxService.RequestKindOf(p!.WorkflowId));
        await c.Sandboxes.WaitForRequestAsync(p.WorkflowId);
        Assert.Empty((await c.Sandboxes.GetAsync(row.Id)).Dns!);

        FakeRedu.Row closed = f.AddSandbox();
        ReduException np = await TestClient.Fails(() => c.Sandboxes.AddPublicNameAsync(closed.Id, new PublicNameInput { Port = 80 }));
        Assert.Equal("sandbox_not_public", np.Code);
    }

    [Fact]
    public async Task ATerminalKeepsItsPasswordOutOfEveryPrint()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox(edit: s => s["public"] = true);
        using ReduClient c = TestClient.Of(f);
        Terminal t = Assert.IsType<Terminal>(await c.Sandboxes.OpenTerminalAsync(row.Id));
        Assert.Equal(TerminalKinds.Web, t.Kind);
        string password = f.Passwords.Last();
        Assert.Equal(password, t.Password);
        Assert.Equal("redu", t.Username);
        Assert.Equal(SandboxService.TerminalPort, t.Port);
        Assert.DoesNotContain(password, t.ToString());
        Assert.Contains("(hidden)", t.ToString());
        Assert.Contains(t.Url, t.ToString());

        // A 202: the password comes with it, the URL with the request's end; OpenTerminalAsync puts them together.
        f.PendingTerminalOpen = 1;
        Terminal t2 = Assert.IsType<Terminal>(await c.Sandboxes.OpenTerminalAsync(row.Id));
        string password2 = f.Passwords.Last();
        Assert.NotEqual(password, password2);
        Assert.Equal(password2, t2.Password);
        Assert.Equal(t.Url, t2.Url);
        Assert.Equal(FakeRedu.TerminalNote, t2.Note);

        f.PendingTerminalOpen = 1;
        Started<IOpenedTerminal> s = await c.Sandboxes.StartOpenTerminalAsync(row.Id);
        Assert.Equal(f.Passwords.Last(), s.Pending!.Password);
        Assert.Equal(TerminalKinds.Web, s.Pending.Kind);
        Assert.DoesNotContain(f.Passwords.Last(), s.Pending.ToString());
        Assert.DoesNotContain(f.Passwords.Last(), s.ToString());
        RequestState st = await c.Sandboxes.WaitForRequestAsync(s.Pending.WorkflowId);
        Assert.Equal("", st.Terminal!.Password);

        TerminalClosed closed = await c.Sandboxes.CloseTerminalAsync(row.Id);
        Assert.Equal(TerminalStates.Stopped, closed.Terminal);
        Assert.True(closed.Stopped);
        Assert.NotNull(closed.DnsId);

        f.PendingTerminalClose = 1;
        TerminalClosed none = await c.Sandboxes.CloseTerminalAsync(row.Id);
        Assert.Equal(TerminalStates.None, none.Terminal);
        Assert.False(none.Stopped);
    }

    [Fact]
    public async Task ATerminalAnswerThisClientDoesNotKnowNeverCarriesItsBodyIntoTheError()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox(edit: s => s["public"] = true);
        f.Inject(new Injection { Path = new Regex("/terminal$"), Method = "POST", Respond = Reply.Json(201, new JsonObject { ["password"] = "secret-pw-123", ["what"] = "?" }) });
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenTerminalAsync(row.Id));
        Assert.Equal(ReduErrorCodes.UnexpectedAnswer, e.Code);
        Assert.Null(e.Details);
        Assert.DoesNotContain("secret-pw-123", e.ToString());
    }

    [Fact]
    public async Task TheTerminalNeedsAPublicSandbox()
    {
        using var f = new FakeRedu();
        FakeRedu.Row row = f.AddSandbox();
        using ReduClient c = TestClient.Of(f);
        ReduException e = await TestClient.Fails(() => c.Sandboxes.OpenTerminalAsync(row.Id));
        Assert.Equal("sandbox_not_public", e.Code);
    }

    [Fact]
    public void RequestKindsAndLimits()
    {
        Assert.Equal(RequestKind.Terminal, SandboxService.RequestKindOf("sandbox-terminal-x"));
        Assert.Equal(RequestKind.Extend, SandboxService.RequestKindOf("SANDBOX-EXTEND-x"));
        Assert.Equal(RequestKind.StateChange, SandboxService.RequestKindOf("sandbox-state-x"));
        Assert.Equal(RequestKind.AddPublicName, SandboxService.RequestKindOf("sandbox-dns-add-x"));
        Assert.Equal(RequestKind.Unknown, SandboxService.RequestKindOf("sandbox-templates-x"));
        Assert.Equal(TimeSpan.FromMinutes(40), SandboxService.RequestLimits[RequestKind.Create]);
        Assert.Equal(TimeSpan.FromMinutes(35), SandboxService.RequestLimits[RequestKind.StateChange]);
    }
}
