using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

internal static class Repo
{
    /// <summary>The repository's root: the folder above the test binaries that holds README.md and dotnet.sh.</summary>
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "README.md")) && File.Exists(Path.Combine(dir.FullName, "dotnet.sh")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("the repository root was not found above " + AppContext.BaseDirectory);
    }
}

public class ReadmeTests
{
    /// <summary>The ```csharp blocks of a Markdown text.</summary>
    internal static List<List<string>> CsharpBlocks(string md)
    {
        var blocks = new List<List<string>>();
        List<string>? cur = null;
        foreach (string line in md.Split('\n'))
        {
            string t = line.Trim();
            if (cur is null && t == "```csharp")
            {
                cur = new List<string>();
            }
            else if (cur is not null && t == "```")
            {
                blocks.Add(cur);
                cur = null;
            }
            else
            {
                cur?.Add(line);
            }
        }
        return blocks;
    }

    /// <summary>The lines with their indentation and blank lines dropped.</summary>
    internal static List<string> Significant(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

    internal static bool ContainsRun(List<string> hay, List<string> needle)
    {
        for (int i = 0; i + needle.Count <= hay.Count; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Count; j++)
            {
                if (hay[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                return true;
            }
        }
        return false;
    }

    [Fact]
    public void EveryCsharpBlockOfTheReadmeIsInTheExamples()
    {
        string root = Repo.Root();
        List<string> examples = Significant(File.ReadAllText(Path.Combine(root, "tests", "Redu.Sandbox.Sdk.Tests", "ReadmeExamples.cs")).Replace("\r", "").Split('\n'));
        foreach ((string file, int least) in new[] { (Path.Combine("docs", "reference.md"), 15), ("README.md", 2) })
        {
            string md = File.ReadAllText(Path.Combine(root, file)).Replace("\r", "");
            List<List<string>> blocks = CsharpBlocks(md);
            Assert.True(blocks.Count >= least, $"expected the C# blocks of {file}, found {blocks.Count}");
            foreach (List<string> block in blocks)
            {
                List<string> needle = Significant(block);
                Assert.True(ContainsRun(examples, needle), $"this block of {file} is not in ReadmeExamples.cs:\n" + string.Join("\n", block));
            }
        }
    }

    [Fact]
    public void TheBlockCheckFindsABlockThatIsMissing()
    {
        // a known negative and a known positive, so that a check that matches everything cannot pass
        var hay = new List<string> { "a", "b", "c" };
        Assert.True(ContainsRun(hay, new List<string> { "b", "c" }));
        Assert.False(ContainsRun(hay, new List<string> { "c", "b" }));
        Assert.Single(CsharpBlocks("x\n```csharp\nint a = 1;\n```\n```sh\nls\n```\n"));
    }

    [Fact]
    public async Task TheExamplesRunAgainstTheFake()
    {
        using var f = new FakeRedu();
        string? oldKey = Environment.GetEnvironmentVariable("REDU_API_KEY");
        string? oldBase = Environment.GetEnvironmentVariable("REDU_API_BASE");
        Environment.SetEnvironmentVariable("REDU_API_KEY", FakeRedu.Key);
        Environment.SetEnvironmentVariable("REDU_API_BASE", f.Url);
        try
        {
            // The examples that read the environment must reach the fake, never production.
            Assert.Equal(f.Url, Environment.GetEnvironmentVariable("REDU_API_BASE"));
            await ReadmeExamples.QuickStart();
            Assert.Single(f.Requests("POST", "/exec$"));
            Assert.Single(f.Requests("DELETE", "^/v1/sandboxes/[^/]+$"));
            await ReadmeExamples.ShortQuickStart();
            Assert.Equal(2, f.Requests("POST", "/exec$").Count);
            Assert.Equal(2, f.Requests("DELETE", "^/v1/sandboxes/[^/]+$").Count);
            Assert.Single(f.Requests("PUT", "/files"));
            Assert.Equal(ReduClient.DefaultBaseUrl, ReadmeExamples.ShortOptions());

            using (ReduClient tokenClient = ReadmeExamples.Token(_ => Task.FromResult(FakeRedu.SessionToken)))
            {
                Assert.Equal(f.Url, tokenClient.BaseUrl);
                await tokenClient.Sandboxes.ListAsync();
                Assert.Equal("Bearer " + FakeRedu.SessionToken, f.Last().Header("Authorization"));
            }
            Assert.Equal(ReduClient.DefaultBaseUrl, ReadmeExamples.Options());
        }
        finally
        {
            Environment.SetEnvironmentVariable("REDU_API_KEY", oldKey);
            Environment.SetEnvironmentVariable("REDU_API_BASE", oldBase);
        }

        using ReduClient client = TestClient.Of(f);
        Assert.True(await ReadmeExamples.Enabled(client));
        Sandbox sb = await ReadmeExamples.Create(client);
        Assert.True(sb.Public);
        Assert.Equal(2.00m, sb.MaxSpend);
        f.PendingCreate = 1;
        Assert.NotNull(await ReadmeExamples.StartCreate(client));
        ExecOutcome run = await ReadmeExamples.Exec(client, sb);
        Assert.Equal(0, run.ExitCode);
        await ReadmeExamples.ExecAgain(client, sb);
        await ReadmeExamples.PublicNames(client, sb);
        TerminalClosed closed = await ReadmeExamples.OpenTerminal(client, sb);
        Assert.Equal((TerminalStates.Stopped, PlatformTerminalStates.NotClosed), (closed.Terminal, closed.PlatformTerminals));
        LifecycleChanged lifecycle = await ReadmeExamples.Lifecycle(client, sb);
        Assert.Equal((300, (decimal?)5m), (lifecycle.IdlePauseS, lifecycle.MaxSpend));
        f.AddEnded();
        EndedSandboxPage last = await ReadmeExamples.LimitsAndEnded(client);
        Assert.Equal((1, (string?)null), (last.Sandboxes.Count, last.NextCursor));
        Assert.Single(f.Requests("GET", "^/v1/sandboxes/limits$"));
        // the lifetime example: no end where the account may have it (a platform with no cap, an account with a card) ...
        f.MaxLifetimeDays = 0;
        Sandbox kept = await ReadmeExamples.LifetimeAndNoEnd(client);
        Assert.Null(kept.ExpiresAt);
        Assert.Equal(0, f.Requests("POST", "^/v1/sandboxes$").Last().Body!["timeout_s"]!.GetValue<int>());
        Assert.True(f.RowOf(kept.Id).Deleted);
        // ... else the longest life the account may give
        f.MaxLifetimeDays = 30;
        Sandbox month = await ReadmeExamples.LifetimeAndNoEnd(client);
        Assert.NotNull(month.ExpiresAt);
        Assert.Equal(2592000, f.Requests("POST", "^/v1/sandboxes$").Last().Body!["timeout_s"]!.GetValue<int>());
        FreeSandbox? free = await ReadmeExamples.TheFreeSandbox(client);
        Assert.Equal((true, 50.0, (string?)null), (free!.Available == true, free.HoursPerMonth ?? 0, free.SandboxId));
        f.BuildsFinishAtOnce = true;
        TemplateBuild build = await ReadmeExamples.TemplateFromImage(client);
        Assert.Equal(TemplateBuildStatus.Done, build.Status);
        Assert.Null(f.PrivateTemplateOf(build.TemplateId!)); // deleted at the example's end
        Sandbox withKey = await ReadmeExamples.Secrets(client, "sk-readme-example");
        Assert.Empty((await client.Sandboxes.GetAsync(withKey.Id)).Secrets!);
        f.Streams = true;
        Assert.Equal(PlatformTerminalStates.Ended, (await ReadmeExamples.OpenTerminal(client, sb)).PlatformTerminals);
        SshSession once = await ReadmeExamples.Ssh(client, sb, "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl me@laptop");
        Assert.Equal(f.SessionTokens.Last(), once.Token);
        Assert.Empty((await client.Sandboxes.GetSshAsync(sb.Id)).Keys);
        f.Streams = false;
        Assert.True((await ReadmeExamples.Extend(client, sb)).Extended);
        SandboxStateResult r = await ReadmeExamples.PauseSuspendResume(client, sb);
        Assert.Equal("disk", r.From);
        Assert.Equal("print('hi')\n", System.Text.Encoding.UTF8.GetString(await ReadmeExamples.Files(client, sb)));
        CommandEnd end = await ReadmeExamples.BackgroundCommands(client, sb);
        Assert.Equal("ran: npm run build\n", end.Stdout);
        SandboxSnapshot snap = await ReadmeExamples.Snapshots(client, sb);
        Assert.Null(f.SnapshotOf(snap.Id)); // deleted at the example's end
        Assert.Equal(snap.Id, (await client.Sandboxes.ListAsync()).Single(x => x.FromSnapshot is not null).FromSnapshot);
        f.NextSnapshotFailure = FakeRedu.SnapshotOutcomeUnknown;
        await ReadmeExamples.TakeOnce(client, sb); // its catch takes outcome unknown, and lists the snapshots
        Assert.Equal("/v1/sandboxes/snapshots", f.Last().Path);
        f.NextSnapshotFailure = FakeRedu.SnapshotNotTaken;
        ReduException notTaken = await TestClient.Fails(() => ReadmeExamples.TakeOnce(client, sb)); // another code is not caught
        Assert.Equal(SandboxErrorCodes.SnapshotNotTaken, notTaken.Code);
        Assert.Equal(sb.Id, (await ReadmeExamples.Fork(client, sb)).ForkedFrom);
        Sandbox locked = await ReadmeExamples.EgressRules(client);
        Assert.Equal(EgressActions.Deny, locked.Egress!.DefaultAction);
        Assert.Equal(2, locked.Egress.Rules.Count);
        EgressChange change = await ReadmeExamples.ChangeEgress(client, locked);
        Assert.Equal(3, change.Egress!.Rules[0].Hosts!.Count);
        Assert.Single(f.Requests("PUT", "^/v1/sandboxes/" + locked.Id + "/egress$"));
        f.Log(sb.Id, new JsonObject { ["type"] = "connect", ["host"] = "pypi.org", ["port"] = 443 });
        Assert.Equal(1, await ReadmeExamples.ConnectionLog(client, sb));
        Sandbox big = await ReadmeExamples.Size(client);
        Assert.Equal(2048, big.MemoryMb);
        Assert.Equal(4, (await ReadmeExamples.Resize(client, big)).Vcpus);
        Assert.Equal(8192, (await ReadmeExamples.ResizeRange(client, big))!.MaxMemoryMb);
        Sandbox work = await ReadmeExamples.Volumes(client);
        Assert.Equal("/work", work.Volumes[0].MountPath);
        Assert.True(f.RowOf(work.Id).Deleted);
        f.Audit(big.Id, ResizeAuditTests.Log(forged: false));
        AuditChain chain = await ReadmeExamples.AuditLog(client, big);
        Assert.Equal((14L, 1L, 15L), (chain.Checked, chain.WithheldCount, chain.Seq));
        string missing = Guid.NewGuid().ToString();
        await ReadmeExamples.Errors(client, missing); // its catch takes the 404
        Assert.Equal("/v1/sandboxes/" + missing, f.Last().Path);
        await Assert.ThrowsAsync<ReduException>(() => ReadmeExamples.Errors(client, "not-a-uuid")); // another code is not caught
    }
}
