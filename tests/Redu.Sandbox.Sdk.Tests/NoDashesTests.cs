using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Redu.Sandbox.Tests;

// No em dash or en dash in any file of this repo (the rule of every redu repo, as redu-sandbox-sdk-go
// no_dashes_test.go checks it). The dashes are written as their code points, so
// this file holds neither.
public class NoDashesTests
{
    private static readonly char[] Dashes = { (char)0x2013, (char)0x2014 };

    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { ".git", "bin", "obj", "artifacts", "TestResults", ".vs" };

    /// <summary>Every file of the repo except git's own and build output.</summary>
    private static List<string> RepoFiles()
    {
        string root = Repo.Root();
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (!Skipped.Contains(Path.GetFileName(sub)))
                {
                    stack.Push(sub);
                }
            }
            files.AddRange(Directory.GetFiles(dir));
        }
        return files.Select(p => Path.GetRelativePath(root, p)).ToList();
    }

    [Fact]
    public void NoDashesInTheRepo()
    {
        string root = Repo.Root();
        var found = RepoFiles().Where(p => File.ReadAllText(Path.Combine(root, p), Encoding.UTF8).IndexOfAny(Dashes) >= 0).ToList();
        Assert.True(found.Count == 0, "an em dash or en dash in: " + string.Join(", ", found));
    }

    [Fact]
    public void TheCheckFindsADashAndWalksEveryFile()
    {
        // a known positive, so that a check that matches nothing cannot pass
        Assert.True(("a " + (char)0x2014 + " b").IndexOfAny(Dashes) >= 0);
        Assert.True(((char)0x2013).ToString().IndexOfAny(Dashes) >= 0);
        Assert.True("a - b".IndexOfAny(Dashes) < 0);
        string all = string.Join(" ", RepoFiles().Select(p => p.Replace('\\', '/')));
        foreach (string want in new[] { "README.md", ".gitignore", "dotnet.sh", "src/Redu.Sandbox.Sdk/ReduClient.cs", "src/Redu.Sandbox.Sdk/Redu.Sandbox.Sdk.csproj", "tests/Redu.Sandbox.Sdk.Tests/FakeRedu.cs" })
        {
            Assert.Contains(want, all);
        }
    }
}
