using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox.Tests;

// The C# examples of docs/reference.md and of README.md. ReadmeTests.cs checks that every ```csharp block of both appears here line for line,
// and runs these methods against the fake redu. If the client's API changes, this stops compiling and the README is
// fixed with it.
internal static class ReadmeExamples
{
    /// <summary>The README's quick start.</summary>
    public static async Task ShortQuickStart()
    {
        using var client = new ReduClient(); // reads REDU_API_KEY
        Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        try
        {
            ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hello" });
            Console.WriteLine($"{run.ExitCode} {run.Stdout}");

            await client.Sandboxes.WriteFileAsync(sb.Id, "/tmp/note.txt", Encoding.UTF8.GetBytes("hi"));
            Console.WriteLine(Encoding.UTF8.GetString(await client.Sandboxes.ReadFileAsync(sb.Id, "/tmp/note.txt")));
        }
        finally
        {
            await client.Sandboxes.DeleteAsync(sb.Id);
        }
    }

    /// <summary>The README's options.</summary>
    public static string ShortOptions()
    {
        using var client = new ReduClient(new ReduClientOptions
        {
            ApiKey = Environment.GetEnvironmentVariable("REDU_API_KEY"),
            BaseUrl = "https://console.redu.cloud", // default: REDU_API_BASE, else this
            RequestTimeout = TimeSpan.FromSeconds(120),
            MaxRateLimitRetries = 2,
        });
        return client.BaseUrl;
    }

    public static async Task QuickStart()
    {
        using var client = new ReduClient(Environment.GetEnvironmentVariable("REDU_API_KEY")!);
        Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", TimeoutS = 600 });
        try
        {
            ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "node -v" });
            Console.WriteLine($"{run.ExitCode} {run.Stdout}");
        }
        finally
        {
            await client.Sandboxes.DeleteAsync(sb.Id);
        }
    }

    public static ReduClient Token(Func<CancellationToken, Task<string>> FreshTokenAsync)
    {
        var client = new ReduClient(new ReduClientOptions
        {
            TokenSource = async cancellationToken => await FreshTokenAsync(cancellationToken), // your sign-in's current access token
        });
        return client;
    }

    public static async Task<bool> Enabled(ReduClient client)
    {
        bool on = await client.SandboxesEnabledAsync();
        return on;
    }

    public static async Task<Sandbox> Create(ReduClient client)
    {
        Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",                                       // a name or id from TemplatesAsync
            Name = "build-42",                                              // optional
            TimeoutS = 3600,                                                // seconds, see "Lifetime and no end"; default 3600
            Env = new Dictionary<string, string> { ["NODE_ENV"] = "test" }, // optional
            Public = true,                                                  // optional: public names and a web terminal
            MaxSpend = 2.00m,                                               // optional, GBP: see "Spend cap"
        });
        return sb;
    }

    public static async Task<Sandbox> LifetimeAndNoEnd(ReduClient client)
    {
        SandboxLimits limits = await client.Sandboxes.LimitsAsync();
        var input = new CreateSandboxInput { Template = "ubuntu-node" };
        if (limits.NoEnd == true)
        {
            input.TimeoutS = SandboxService.NoEnd; // no end: it runs until it is deleted
        }
        else if (limits.MaxLifetimeS is int longest)
        {
            input.TimeoutS = longest;              // the longest this account may give
        }
        Sandbox kept = await client.Sandboxes.CreateAsync(input);
        Console.WriteLine(kept.ExpiresAt ?? "no end");
        await client.Sandboxes.DeleteAsync(kept.Id);
        return kept;
    }

    public static async Task<FreeSandbox?> TheFreeSandbox(ReduClient client)
    {
        FreeSandbox? free = (await client.Sandboxes.LimitsAsync()).FreeSandbox; // null: redu does not say
        if (free is not null)
        {
            Console.WriteLine($"{free.Available} {free.HoursUsed} of {free.HoursPerMonth} hours used, {free.HoursLeft} left until {free.ResetsAt}");
        }
        return free;
    }

    public static async Task<Sandbox?> StartCreate(ReduClient client)
    {
        Started<Sandbox> started = await client.Sandboxes.StartCreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
        Sandbox? sb = started.Value;
        if (started.Pending is not null)
        {
            RequestState state = await client.Sandboxes.WaitForRequestAsync(started.Pending.WorkflowId);
            sb = state.Sandbox;
        }
        return sb;
    }

    public static async Task<ExecOutcome> Exec(ReduClient client, Sandbox sb)
    {
        ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput
        {
            Argv = new[] { "node", "-e", "console.log(1 + 1)" }, // or Command = "echo hi" (run by /bin/sh -c)
            Env = new Dictionary<string, string> { ["A"] = "1" },
            Cwd = "/root",
            Stdin = "...",
            TimeoutMs = 30000, // 1000 to 30000
        });
        if (run.ExitCode is int code) // null when a signal ended it (run.Signal)
        {
            Console.WriteLine($"{code} {run.Stdout} {run.Stderr} {run.StdoutTruncated} {run.StderrTruncated}");
        }
        Console.WriteLine($"{run.DurationMs} {run.IdempotencyKey} {run.Attempts}");
        return run;
    }

    public static async Task ExecAgain(ReduClient client, Sandbox sb)
    {
        try
        {
            await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hi" });
        }
        catch (ReduException e) when (e.Ran == Ran.Unknown)
        {
            await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hi" },
                new ExecOptions { IdempotencyKey = e.IdempotencyKey });
        }
    }

    public static async Task PublicNames(ReduClient client, Sandbox sb)
    {
        await client.Sandboxes.ExecAsync(sb.Id, new ExecInput
        {
            Command = "nohup node -e \"require('http').createServer((q, s) => s.end('ok')).listen(8000, '0.0.0.0')\" > /tmp/http.log 2>&1 &",
        });
        PublicName name = await client.Sandboxes.AddPublicNameAsync(sb.Id, new PublicNameInput { Port = 8000 });
        Console.WriteLine(name.Url); // https://...redu.cloud
        await client.Sandboxes.RemovePublicNameAsync(sb.Id, name.Id);
    }

    public static async Task<TerminalClosed> OpenTerminal(ReduClient client, Sandbox sb)
    {
        IOpenedTerminal opened = await client.Sandboxes.OpenTerminalAsync(sb.Id, new TerminalInput { Cols = 120, Rows = 40 });
        if (opened is TerminalSession session)
        {
            Console.WriteLine($"{session.Url} {session.Subprotocols.Count}"); // open within 60 seconds, once, with a websocket client of your own
        }
        else if (opened is Terminal web)
        {
            Console.WriteLine($"{web.Url} {web.Username} {web.Password}"); // the web terminal: the password is answered only now
        }
        TerminalClosed closed = await client.Sandboxes.CloseTerminalAsync(sb.Id);
        Console.WriteLine($"{closed.Terminal} {closed.PlatformTerminals}"); // stopped, none or not_stopped; ended or not_closed
        return closed;
    }

    public static async Task<LifecycleChanged> Lifecycle(ReduClient client, Sandbox sb)
    {
        SandboxLifecycle l = await client.Sandboxes.GetLifecycleAsync(sb.Id);
        Console.WriteLine($"{l.IdlePauseS} {l.ExpiresAt} {l.MaxExpiresAt} {l.Spend} {l.MaxSpend}");
        LifecycleChanged after = await client.Sandboxes.SetLifecycleAsync(sb.Id, new LifecycleInput { IdlePauseS = 300, MaxSpend = 5m, TimeoutS = 7200 });
        Console.WriteLine($"{after.Changed.IdlePauseS?.To} {after.Changed.MaxSpend?.To} {after.Changed.ExpiresAt?.Extended}");
        return after;
    }

    public static async Task<EndedSandboxPage> LimitsAndEnded(ReduClient client)
    {
        SandboxLimits limits = await client.Sandboxes.LimitsAsync();
        Console.WriteLine($"{limits.Available.Vcpus} vCPUs left, {limits.Used.Sandboxes} sandboxes, {limits.Snapshots.Used} of {limits.Snapshots.Limit} snapshots");
        EndedSandboxPage page = await client.Sandboxes.ListEndedAsync(limit: 20);
        while (true)
        {
            foreach (EndedSandbox s in page.Sandboxes)
            {
                Console.WriteLine($"{s.Id} {s.EndedAt} {s.EndReason} {s.Spend}");
            }
            if (page.NextCursor is null)
            {
                break;
            }
            page = await client.Sandboxes.ListEndedAsync(limit: 20, cursor: page.NextCursor);
        }
        return page;
    }

    public static async Task<TemplateBuild> TemplateFromImage(ReduClient client)
    {
        TemplateBuild build = await client.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "my-python", Image = "python:3.12", MemoryMb = 2048 });
        while (!build.HasEnded) // done or failed
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            build = await client.Sandboxes.GetTemplateBuildAsync(build.Id); // with its Log
        }
        if (build.TemplateId is not null)
        {
            Sandbox mine = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = build.TemplateId });
            Console.WriteLine($"{mine.Id} {mine.Template}"); // my-python
            await client.Sandboxes.DeleteAsync(mine.Id);
            await client.Sandboxes.DeleteTemplateAsync(build.TemplateId); // its storage charge ends
        }
        return build;
    }

    public static async Task<Sandbox> Secrets(ReduClient client, string openAiKey)
    {
        Sandbox withKey = await client.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Secrets = new List<SecretInput>
            {
                new() { Name = "OPENAI_API_KEY", Value = openAiKey, Hosts = new[] { "api.openai.com" } },
            },
        });
        Console.WriteLine($"{withKey.Secrets![0].Name} {withKey.Secrets[0].Hosts[0]}"); // names and hosts, never a value
        await client.Sandboxes.SetSecretsAsync(withKey.Id, new List<SecretInput>()); // replaces them all, values included; empty removes them
        await client.Sandboxes.RemoveSecretsAsync(withKey.Id);
        return withKey;
    }

    public static async Task<SshSession> Ssh(ReduClient client, Sandbox sb, string publicKey)
    {
        SandboxSsh ssh = await client.Sandboxes.AddSshKeyAsync(sb.Id, publicKey); // the one line of your .pub file
        Console.WriteLine(ssh.Connect!.SshConfig);                      // for ~/.ssh/config
        Console.WriteLine(string.Join("\n", ssh.KnownHosts));           // for ~/.ssh/known_hosts
        SshSession once = await client.Sandboxes.OpenSshAsync(sb.Id);
        Console.WriteLine(once.Ssh); // a ready ssh command for one connection, within 60 seconds
        await client.Sandboxes.RemoveSshKeyAsync(sb.Id, ssh.Keys[0].Fingerprint);
        await client.Sandboxes.RemoveAllSshKeysAsync(sb.Id); // and the SSH server stops
        return once;
    }

    public static async Task<ExtendedSandbox> Extend(ReduClient client, Sandbox sb)
    {
        ExtendedSandbox x = await client.Sandboxes.ExtendAsync(sb.Id, 7200); // seconds from now, or SandboxService.NoEnd
        Console.WriteLine($"{x.ExpiresAt} {x.PreviousExpiresAt} {x.Extended} {x.Capped} {x.MaxExpiresAt}");
        return x;
    }

    public static async Task<SandboxStateResult> PauseSuspendResume(ReduClient client, Sandbox sb)
    {
        await client.Sandboxes.PauseAsync(sb.Id);   // CPUs stop, memory kept: no CPU charge
        await client.Sandboxes.SuspendAsync(sb.Id); // memory saved and freed: no memory charge
        SandboxStateResult r = await client.Sandboxes.ResumeAsync(sb.Id);
        Console.WriteLine($"{r.Status} {r.From}"); // running disk
        return r;
    }

    public static async Task<byte[]> Files(ReduClient client, Sandbox sb)
    {
        await client.Sandboxes.WriteFileAsync(sb.Id, "/root/app/main.py", Encoding.UTF8.GetBytes("print('hi')\n"),
            new WriteFileOptions { Mode = "644" });
        byte[] data = await client.Sandboxes.ReadFileAsync(sb.Id, "/root/app/main.py"); // at most 8 MiB
        Console.WriteLine(Encoding.UTF8.GetString(data));
        using var copy = new MemoryStream(); // any Stream: a FileStream, a hash
        await client.Sandboxes.ReadLargeFileAsync(sb.Id, "/root/app/main.py", copy);
        await foreach (FileRange part in client.Sandboxes.ReadFileRangesAsync(sb.Id, "/root/app/main.py"))
        {
            Console.WriteLine($"{part.Offset} {part.Data.Length} {part.Size}"); // Size is -1 while the sandbox does not know it
        }
        return copy.ToArray();
    }

    public static async Task<CommandEnd> BackgroundCommands(ReduClient client, Sandbox sb)
    {
        StartedCommand cmd = await client.Sandboxes.StartCommandAsync(sb.Id, new CommandInput { Command = "npm run build", Cwd = "/root/app" });
        await foreach (CommandOutput output in client.Sandboxes.FollowCommandAsync(sb.Id, cmd.Id))
        {
            Console.Write(output.Stdout);
        }
        CommandEnd end = await client.Sandboxes.WaitForCommandAsync(sb.Id, cmd.Id); // or all of it at the end
        Console.WriteLine($"{end.Command.ExitCode} {end.Stdout} {end.StdoutLost}");
        await client.Sandboxes.StopCommandAsync(sb.Id, cmd.Id, Signals.Kill); // TERM by default
        return end;
    }

    public static async Task<SandboxSnapshot> Snapshots(ReduClient client, Sandbox sb)
    {
        SandboxSnapshot snap = await client.Sandboxes.TakeSnapshotAsync(sb.Id, "before-upgrade"); // its files, memory and running programs
        Sandbox again = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = snap.Id, Name = "from-snapshot" });
        IReadOnlyList<SandboxSnapshot> all = await client.Sandboxes.ListSnapshotsAsync(); // oldest first, each with its Status
        await client.Sandboxes.DeleteSnapshotAsync(snap.Id); // sandboxes made from it keep running
        Console.WriteLine($"{again.FromSnapshot} {all.Count}");
        return snap;
    }

    public static async Task TakeOnce(ReduClient client, Sandbox sb)
    {
        try
        {
            await client.Sandboxes.TakeSnapshotAsync(sb.Id);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.SnapshotOutcomeUnknown)
        {
            IReadOnlyList<SandboxSnapshot> maybe = await client.Sandboxes.ListSnapshotsAsync(); // it may exist: look first
            Console.WriteLine($"{maybe.Count} {e.Hint}");
        }
    }

    public static async Task<Sandbox> Size(ReduClient client)
    {
        Sandbox big = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Vcpus = 2, MemoryMb = 2048, DiskGb = 8 });
        Console.WriteLine($"{big.Vcpus} vCPUs, {big.MemoryMb} MB"); // 2 vCPUs, 2048 MB
        return big;
    }

    public static async Task<Sandbox> Volumes(ReduClient client)
    {
        Sandbox work = await client.Sandboxes.CreateAsync(new CreateSandboxInput
        {
            Template = "ubuntu-node",
            Volumes = new List<VolumeMount> { new() { Id = "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c01", MountPath = "/work" } }, // GET /v1/volumes/list
        });
        Console.WriteLine($"{work.Volumes[0].MountPath} {work.Volumes[0].Status}"); // /work attached
        await client.Sandboxes.DeleteAsync(work.Id); // the volume is unmounted and detached, and keeps its data
        return work;
    }

    public static async Task<ResizedSandbox> Resize(ReduClient client, Sandbox big)
    {
        ResizedSandbox r = await client.Sandboxes.ResizeAsync(big.Id, new ResizeInput { Vcpus = 4, MemoryMb = 4096 });
        Console.WriteLine($"{r.Resize!.From!.Vcpus} to {r.Resize.To!.Vcpus} vCPUs, GBP {r.Price!.BusyPerHour} an hour busy");
        return r;
    }

    public static async Task<SandboxResizeRange?> ResizeRange(ReduClient client, Sandbox big)
    {
        SandboxResizeRange? range = (await client.Sandboxes.GetAsync(big.Id)).ResizeRange; // null: see below
        if (range is not null)
        {
            Console.WriteLine($"{range.MinVcpus} to {range.MaxVcpus} vCPUs, up to {range.MaxMemoryMb} MB");
            Console.WriteLine(range.Allows(vcpus: 2, memoryMb: 2048) ? "inside" : "outside"); // inside
        }
        return range;
    }

    public static async Task<AuditChain> AuditLog(ReduClient client, Sandbox big)
    {
        var chain = new AuditChain();
        await foreach (AuditEvent e in client.Sandboxes.ReadAuditLogAsync(big.Id))
        {
            chain.Add(e); // AuditChainException where the chain breaks
        }
        Console.WriteLine($"{chain.Checked} records checked, {chain.WithheldCount} withheld, up to {chain.Seq}");
        return chain;
    }

    public static async Task<Sandbox> Fork(ReduClient client, Sandbox sb)
    {
        Sandbox copy = await client.Sandboxes.ForkAsync(sb.Id, new ForkInput { Name = "try-2", TimeoutS = 600 });
        Console.WriteLine($"{copy.Id} {copy.ForkedFrom}"); // a new sandbox, running; ForkedFrom is sb.Id
        return copy;
    }

    public static async Task<Sandbox> EgressRules(ReduClient client)
    {
        EgressPolicy egress = EgressPolicy.DenyByDefault( // a connection no rule matches is refused
            EgressRule.AllowHosts("pypi.org", "*.pythonhosted.org").OnPorts(443),
            EgressRule.AllowCidrs("198.51.100.0/24").OnPortRange(5432, 5433));
        Sandbox locked = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = egress });
        Console.WriteLine($"{locked.Egress!.DefaultAction} {locked.Egress.Rules.Count}"); // deny 2
        return locked;
    }

    public static async Task<EgressChange> ChangeEgress(ReduClient client, Sandbox locked)
    {
        EgressChange change = await client.Sandboxes.ChangeEgressAsync(locked.Id, EgressPolicy.DenyByDefault(
            EgressRule.AllowHosts("pypi.org", "*.pythonhosted.org", "registry.npmjs.org").OnPorts(443)));
        Console.WriteLine($"{change.Egress!.Rules[0].Hosts!.Count} hosts, {change.ConnectionsClosed} connections closed");
        return change;
    }

    public static async Task<long> ConnectionLog(ReduClient client, Sandbox sb)
    {
        EgressLog page = await client.Sandboxes.GetEgressLogAsync(sb.Id, since: 0, limit: 100); // one page
        long last = 0;
        await foreach (EgressEvent e in client.Sandboxes.ReadEgressLogAsync(sb.Id))
        {
            Console.WriteLine($"{e.Type} {e.Host} {e.Port}");
            last = e.Seq;
        }
        await foreach (EgressEvent e in client.Sandboxes.ReadEgressLogAsync(sb.Id, new EgressLogOptions { Since = last }))
        {
            Console.WriteLine(e.Type); // only what came after
        }
        Console.WriteLine(page.Events.Count);
        return last;
    }

    public static async Task Errors(ReduClient client, string id)
    {
        try
        {
            await client.Sandboxes.GetAsync(id);
        }
        catch (ReduException e) when (e.Code == "sandbox_not_found")
        {
            Console.WriteLine($"{e.Status} {e.Message} {e.Hint}"); // 404, and redu's own sentences
        }
    }

    public static string Options()
    {
        using var client = new ReduClient(new ReduClientOptions
        {
            ApiKey = Environment.GetEnvironmentVariable("REDU_API_KEY"),
            BaseUrl = "https://console.redu.cloud",
            HttpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, // yours is not disposed by the client
            RequestTimeout = TimeSpan.FromSeconds(120), // one HTTP request; redu holds a sandbox request up to about 40 s
            PollInterval = TimeSpan.FromSeconds(5),     // between reads of a request that answered 202
            MaxRateLimitRetries = 2,
            UserAgent = "my-agent/1.0",
        });
        return client.BaseUrl;
    }
}
